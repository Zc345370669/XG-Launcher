// SPDX-License-Identifier: MIT
using XG.Core;

namespace XGLauncher;

internal sealed class MinecraftVersionPicker
{
    private readonly Dictionary<string, string> kinds = new(StringComparer.Ordinal);
    private readonly bool allowAny;
    private string[] choicesSnapshot = [];
    internal UnifiedExpandableSelect Select { get; }

    internal MinecraftVersionPicker(string title, bool allowAny)
    {
        this.allowAny = allowAny;
        Select = new UnifiedExpandableSelect
        {
            Title = title, PreservePopupGeometry = true, Searchable = true, FilterLabels = ["正式版", "快照与测试版", "历史及其他"],
            GroupFilter = (group, choice) => choice is string version &&
                (allowAny && version == "全部" || group switch
                {
                    0 => kinds.GetValueOrDefault(version) == "release",
                    1 => kinds.GetValueOrDefault(version) == "snapshot",
                    _ => kinds.GetValueOrDefault(version) is not ("release" or "snapshot")
                })
        };
    }

    internal void Update(GameService.OfficialVersion[] manifest, string? saved = null)
    {
        var previous = Select.SelectedItem as string ?? saved;
        kinds.Clear();
        var choices = new List<string>();
        if (allowAny) choices.Add("全部");
        foreach (var version in manifest)
            if (kinds.TryAdd(version.Id, version.Type)) choices.Add(version.Id);
        if (previous != null && !choices.Contains(previous)) choices.Add(previous);
        if (!choices.SequenceEqual(choicesSnapshot))
        {
            choicesSnapshot = choices.ToArray();
            Select.ItemsSource = choicesSnapshot;
        }
        Select.SelectedItem = previous ?? (allowAny ? "全部" :
            manifest.FirstOrDefault(version => version.Type == "release")?.Id);
    }
}
