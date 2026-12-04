// SPDX-License-Identifier: MIT
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

namespace XG.Core;

public sealed record Download(Guid Id, ModFile File, string Target, string State = "已暂停", string? Error = null, string Category = "模组", string? Instance = null, int Priority = 0, Guid? InstanceId = null, string? InstanceConfiguration = null, string? ModProjectId = null, Guid? ModBatch = null, string? RootVersionId = null, string? ModVersionId = null, string? BatchPlan = null);

/// <summary>
/// 维护模组文件队列、优先级和持久化状态，校验完成后才提交目标文件。
/// </summary>
public sealed class Downloads
{
    private readonly HttpClient http;
    private readonly string index;
    private readonly string? portableRoot;
    private readonly List<(Download Job, TaskCompletionSource Ready)> waiting = [];
    private int running;
    private int concurrency = 16;
    public string Mode { get; private set; } = "均衡";
    public DownloadActivity Activity => DownloadTuning.Activity(http);
    public int Concurrency => concurrency;
    public int SpeedLimitMiB { get; private set; }
    private readonly HashSet<Guid> cancelled = [];
    private readonly Dictionary<Guid, CancellationTokenSource> active = [];
    private readonly Dictionary<Guid, TaskCompletionSource> completions = [];
    private bool preparingExit;
    private readonly List<Download> items;
    public event Action? Changed;
    public IReadOnlyList<Download> Items => items.AsReadOnly();

    public Downloads(HttpClient http, string root, string? portableRoot = null)
    {
        this.http = http;
        this.portableRoot = portableRoot;
        var options = Path.Combine(root, "download-concurrency.json");
        if (File.Exists(options)) concurrency = Math.Clamp(JsonSerializer.Deserialize<int>(File.ReadAllText(options)), 1, 32);
        var modeFile=Path.Combine(root,"download-mode.json");
        if(File.Exists(modeFile)) Mode=JsonSerializer.Deserialize<string>(File.ReadAllText(modeFile)) ?? "均衡";
        DownloadTuning.Configure(http,concurrency,Mode!="手动");
        index = Path.Combine(root, "downloads.json");
        var speed = Path.Combine(root, "download-speed.json");
        if (File.Exists(speed)) SpeedLimitMiB = Math.Clamp(JsonSerializer.Deserialize<int>(File.ReadAllText(speed)), 0, 100);
        VerifiedTransfer.SetSpeedLimit(http, SpeedLimitMiB * 1048576L);
        items = File.Exists(index) ? JsonSerializer.Deserialize<List<Download>>(File.ReadAllText(index))
            ?? throw new InvalidDataException("下载索引为空。") : [];
        for (var i = 0; i < items.Count; i++)
        {
            if (portableRoot != null && !Path.IsPathRooted(items[i].Target))
            {
                var parts = items[i].Target.Split('/');
                items[i] = items[i] with { Target = parts.Aggregate(portableRoot, InstanceStore.SafeFile) };
            }
            if (items[i].State is "等待中" or "连接中" or "下载中" or "校验中" or "安装中" or "等待提交") items[i] = items[i] with { State = "已暂停" };
        }
    }

    public static void Validate(ModFile file)
    {
        if (file.Url.Scheme != "https" || file.Url.Host != "cdn.modrinth.com" ||
            file.Url.UserInfo.Length != 0 || !file.Url.IsDefaultPort || file.Size < 1 ||
            file.Sha512.Length != 128 || !file.Sha512.All(Uri.IsHexDigit))
            throw new InvalidDataException("缺少受支持的文件地址或 SHA-512 校验值。");
    }

    public Download Enqueue(ModFile file, string directory, string? instance = null, string category = "模组", Guid? instanceId = null, string? instanceConfiguration = null, string? modProjectId = null, Guid? modBatch = null, string? rootVersionId = null, string? modVersionId = null)
    {
        Validate(file);
        var target = InstanceStore.SafeFile(directory, file.Name);
        if (items.Any(d => d.State is not ("已完成" or "已取消") && string.Equals(d.Target, target, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("此文件已有下载任务。");
        var task = new Download(Guid.NewGuid(), file, target, Category: category, Instance: instance, InstanceId: instanceId, InstanceConfiguration: instanceConfiguration, ModProjectId: modProjectId, ModBatch: modBatch, RootVersionId: rootVersionId, ModVersionId: modVersionId);
        items.Add(task);
        Persist();
        return task;
    }

    public void Pause(Guid id)
    {
        if (active.TryGetValue(id, out var source)) source.Cancel();
    }

    public void Cancel(Guid id)
    {
        var batch = items.FirstOrDefault(x => x.Id == id)?.ModBatch;
        foreach (var target in batch == null ? [id] : items.Where(x => x.ModBatch == batch).Select(x => x.Id).ToArray())
            CancelOne(target);
    }

    private void CancelOne(Guid id)
    {
        var position = items.FindIndex(x => x.Id == id);
        if (position < 0 || items[position].State is "已完成" or "已取消") return;
        if (active.TryGetValue(id, out var source))
        {
            cancelled.Add(id);
            source.Cancel();
            return;
        }
        var job = items[position];
        if (job.ModBatch == null || !ModBatchCommit.NeedsRecovery(Path.GetDirectoryName(job.Target)!)) ResetStage(job);
        items[position] = job with { State = "已取消", Error = null };
        Persist();
    }

    public static string StagingPath(Download job)
    {
        if (job.ModBatch is not { } batch) return job.Target + "." + job.Id.ToString("N") + ".part";
        return Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(job.Target))!,
            ".xg-mod-stage", batch.ToString("N"), job.Id.ToString("N") + ".part");
    }

    private static void GuardStage(Download job)
    {
        var path = StagingPath(job);
        ModImport.NoDirectoryLinks(Path.GetDirectoryName(path)!);
        foreach (var candidate in new[] { path, path + ".etag", path + ".identity.json" })
        {
            try
            {
                if (File.GetAttributes(candidate).HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException("下载暂存文件路径含链接。");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    private static void ResetStage(Download job)
    {
        GuardStage(job);
        var path = StagingPath(job);
        VerifiedTransfer.Reset(path);
        var directory = Path.GetDirectoryName(path)!;
        if (job.ModBatch != null && Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
            Directory.Delete(directory);
    }

    public void UpdateModBatchPlan(Guid batch, string plan)
    {
        var index = items.FindLastIndex(x => x.ModBatch == batch);
        if (index < 0 || items[index].BatchPlan == plan) return;
        items[index] = items[index] with { BatchPlan = plan };
        Persist();
    }

    public void DiscardModChoice(Download job)
    {
        if (job.ModBatch == null || job.Category != "模组依赖" || active.ContainsKey(job.Id))
            throw new InvalidOperationException("无法替换此候选下载。");
        var index = items.FindIndex(x => x.Id == job.Id && x.ModBatch == job.ModBatch && x.State != "已完成");
        if (index < 0) throw new InvalidOperationException("候选下载状态已变化。");
        ResetStage(job);
        items.RemoveAt(index);
        Persist();
    }

    public void CompleteModBatch(Guid batch, bool recovered = false)
    {
        for (var i = 0; i < items.Count; i++)
        {
            if (items[i].ModBatch != batch || !recovered && items[i].State != "等待提交") continue;
            var job = items[i];
            items[i] = job with { State = "已完成", Error = null };
            try { ResetStage(job); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { items[i] = items[i] with { Error = "安装已完成，未能清理暂存文件。" }; }
        }
        Persist();
    }

    public void SetModBatchOutcome(Guid batch, string? error = null, bool discardStaged = false)
    {
        for (var i = 0; i < items.Count; i++)
        {
            var job = items[i];
            if (job.ModBatch != batch || job.State == "已完成") continue;
            var message = error ?? job.Error;
            if (discardStaged && !ModBatchCommit.NeedsRecovery(Path.GetDirectoryName(job.Target)!))
            {
                try { ResetStage(job); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { message = (message ?? "") + " 未能清理暂存文件：" + job.File.Name; }
            }
            items[i] = job with { State = job.State == "已取消" ? "已取消" : message == null ? "已暂停" : "失败",
                Error = message };
        }
        Persist();
    }

    /// <summary>暂停活动和排队中的传输，保留续传文件并等待句柄释放后保存队列。</summary>
    public async Task PauseForExitAsync()
    {
        if (preparingExit) throw new InvalidOperationException("正在保存下载任务，请稍后重试。");
        preparingExit = true;
        try
        {
            var pending = completions.Values.Select(x => x.Task).ToArray();
            foreach (var source in active.Values.ToArray()) source.Cancel();
            // 单个暂停只解除等待；退出必须等待同一 HTTP 会话拥有的真实共享传输停止写入。
            await VerifiedTransfer.StopForExitAsync(http);
            await Task.WhenAll(pending);
            Persist();
        }
        finally { preparingExit = false; }
    }

    public void ClearCompleted()
    {
        items.RemoveAll(x => x.State is "已完成" or "已取消");
        Persist();
    }

    private void Persist()
    {
        InstanceStore.WriteJson(index, items.Select(job =>
        {
            if (portableRoot is null) return job;
            var relative = Path.GetRelativePath(portableRoot, job.Target);
            return !Path.IsPathRooted(relative) && relative.Split(Path.DirectorySeparatorChar)[0] != ".."
                ? job with { Target = relative.Replace('\\', '/') } : job;
        }).ToArray());
        Changed?.Invoke();
    }

    public void SetConcurrency(int value)
    {
        value = Math.Clamp(value, 1, 32);
        InstanceStore.WriteJson(Path.Combine(Path.GetDirectoryName(index)!, "download-concurrency.json"), value);
        concurrency = value;
        DownloadTuning.Configure(http, value, Mode != "手动");
        Dispatch();
    }

    public void SetMode(string mode)
    {
        if(mode is not ("稳定" or "均衡" or "高速" or "手动")) throw new ArgumentException("下载模式无效。");
        Mode=mode; InstanceStore.WriteJson(Path.Combine(Path.GetDirectoryName(index)!,"download-mode.json"),mode);
        SetConcurrency(mode switch { "稳定"=>8,"均衡"=>16,"高速"=>32,_=>concurrency });
    }

    public void SetSpeedLimit(int value)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(value);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(value, 100);
        InstanceStore.WriteJson(Path.Combine(Path.GetDirectoryName(index)!, "download-speed.json"), value);
        SpeedLimitMiB = value;
        VerifiedTransfer.SetSpeedLimit(http, value * 1048576L);
    }

    public void SetPriority(Guid id, bool high)
    {
        var position = items.FindIndex(job => job.Id == id);
        if (position < 0) return;
        items[position] = items[position] with { Priority = high ? 1 : 0 };
        Persist();
        Dispatch();
    }

    private void Dispatch()
    {
        while (running < Math.Min(8, concurrency) && waiting.Count > 0)
        {
            var next = waiting.MaxBy(entry => items.First(job => job.Id == entry.Job.Id).Priority);
            waiting.Remove(next);
            running++;
            next.Ready.SetResult();
        }
    }

    /// <summary>
    /// 等待队列准入，下载并校验暂存文件，提交前再次检查实例是否允许写入。
    /// </summary>
    /// <remarks>任务查找或文件预检异常仍可向调用方传播。队列集合未提供通用并发读写保证；调用方需保持既有调度上下文。底层门控锁不等于整个服务线程安全。</remarks>
    /// <param name="id">已有下载任务标识。</param>
    /// <param name="changed">任务状态更新通知。</param>
    /// <param name="progress">已传输字节和总字节通知。</param>
    /// <param name="mayCommit">提交前的实例状态检查；返回false时保留错误状态。</param>
    /// <param name="validateStaged">完整性校验后执行的可选文件验证。</param>
    /// <param name="commitStaged">非批量下载的可选提交回调，参数为暂存路径和目标路径。</param>
    /// <param name="stageOnly">批量任务只暂存并验证，由事务统一提交。</param>
    /// <returns>提交成功或文件已就绪返回true；未执行或已处理的暂停、取消、传输失败返回false。</returns>
    public async Task<bool> RunAsync(Guid id, Action changed, Action<long, long> progress, Func<bool> mayCommit,
        Func<string, CancellationToken, Task>? validateStaged = null, Action<string, string>? commitStaged = null, bool stageOnly = false)
    {
        var job = items.Single(x => x.Id == id);
        if (preparingExit || job.State is "已完成" or "已取消" || active.ContainsKey(id)) return false;
        if (stageOnly != (job.ModBatch != null)) throw new InvalidOperationException("模组批次必须统一提交。");
        Validate(job.File);
        GuardStage(job);
        using var source = new CancellationTokenSource();
        active.Add(id, source);
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        completions.Add(id, completion);
        var token = source.Token;
        var acquired = false;
        var temporary = StagingPath(job);
        void Update(string state, string? error = null)
        {
            var position = items.FindIndex(x => x.Id == id);
            items[position] = items[position] with { State = state, Error = error };
            Persist();
            changed();
        }

        try
        {
            Update("等待中");
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var entry = (job, ready);
            waiting.Add(entry);
            Dispatch();
            try { await ready.Task.WaitAsync(token); }
            finally
            {
                acquired = ready.Task.IsCompletedSuccessfully;
                waiting.Remove(entry);
            }
            token.ThrowIfCancellationRequested();
            await VerifiedTransfer.StageAsync(http, job.File.Url, temporary, job.File.Size, job.File.Sha512, progress,
                state => Update(state), token, isolated: stageOnly);
            token.ThrowIfCancellationRequested();
            if (stageOnly)
            {
                Update("等待提交");
                return true;
            }
            if (validateStaged != null) await validateStaged(temporary, token);
            token.ThrowIfCancellationRequested();
            if (!mayCommit()) throw new IOException("实例正在运行，请在退出游戏后重试。");
            Update("安装中");
            if (await VerifiedTransfer.MatchesAsync(job.Target, job.File.Size, job.File.Sha512, token))
                VerifiedTransfer.Reset(temporary);
            else if (commitStaged == null) File.Move(temporary, job.Target, false);
            else commitStaged(temporary, job.Target);
            VerifiedTransfer.ClearMetadata(temporary);
            Update("已完成");
            return true;
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested)
        {
            if (cancelled.Remove(id)) { ResetStage(job); Update("已取消"); }
            else Update("已暂停");
        }
        catch (Exception ex) { Update("失败", VerifiedTransfer.Describe(ex)); }
        // 只归还真正获得的队列名额，随后唤醒等待任务；using负责释放当前取消源。
        finally
        {
            if (acquired) running--;
            Dispatch();
            active.Remove(id);
            cancelled.Remove(id);
            completions.Remove(id);
            completion.TrySetResult();
        }
        return false;
    }
}
