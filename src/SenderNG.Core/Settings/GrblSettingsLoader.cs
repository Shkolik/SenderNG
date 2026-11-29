/*
 * GrblSettingsLoader.cs - fetch, merge and assemble the grbl settings view model
 */

/*

Copyright (c) 2026 Andrew Shkolik
All rights reserved.

Redistribution and use in source and binary forms, with or without modification,
are permitted provided that the following conditions are met:

· Redistributions of source code must retain the above copyright notice, this
list of conditions and the following disclaimer.

· Redistributions in binary form must reproduce the above copyright notice, this
list of conditions and the following disclaimer in the documentation and/or
other materials provided with the distribution.

· Neither the name of the copyright holder nor the names of its contributors may
be used to endorse or promote products derived from this software without
specific prior written permission.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS" AND
ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE IMPLIED
WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE
DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT OWNER OR CONTRIBUTORS BE LIABLE FOR
ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES
(INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES;
LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND ON
ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT
(INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE OF THIS
SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.

*/

using CNC.Core.Abstractions;
using SenderNG.Core.Localization;

namespace SenderNG.Core.Settings;

/// <summary>
/// Snapshot produced by <see cref="GrblSettingsLoader"/>: the assembled group tree
/// (children populated, empty groups dropped) and the flat setting list. Values are
/// the board's current <c>$$</c> dump; names/metadata come from the controller
/// (<c>$ES</c>/<c>$EG</c>, grblHAL) or the embedded English catalog (classic grbl).
/// </summary>
public sealed record GrblSettingsSnapshot(
    IReadOnlyList<GrblSettingGroup> TopGroups,
    IReadOnlyList<GrblSetting> Settings,
    bool MetadataFromController);

/// <summary>
/// Builds the settings tree for the widget from the wire:
///   <c>$$</c> values          — current values (all firmwares)
///   <c>$ES</c> + <c>$EG</c>   — metadata + group tree (grblHAL with ENUMS)
///   embedded en.json catalog  — the fallback for classic grbl 1.1/1.2i, which sends
///                               only <c>$$</c>: the classic settings are a subset of
///                               the grblHAL ones, so names, descriptions, types,
///                               min/max and the group tree all come from the catalog.
/// The localized name/description guard (<see cref="LocalizationService.ApplySettingStrings"/>)
/// runs on every setting so locale overrides apply only when the English names match.
/// </summary>
public sealed class GrblSettingsLoader
{
    private readonly IGrblSettingsProvider _provider;
    private readonly LocalizationService _localization;

    public GrblSettingsLoader(IGrblSettingsProvider provider, LocalizationService localization)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _localization = localization ?? throw new ArgumentNullException(nameof(localization));
    }

    public async Task<GrblSettingsSnapshot> LoadAsync()
    {
        // 1. Current values — every firmware answers $$.
        var values = new SortedDictionary<int, string>();
        foreach (var line in await _provider.GetSettingLinesAsync())
        {
            if (GrblSettingsParser.ParseValueLine(line) is { } parsed)
                values[parsed.Id] = parsed.Value;
        }

        // 2. Metadata — $ES on grblHAL ENUMS boards, else the embedded catalog.
        var metadata = new Dictionary<int, GrblSetting>();
        foreach (var line in await _provider.GetSettingDetailLinesAsync())
        {
            if (GrblSettingsParser.ParseSettingLine(line) is { } setting)
                metadata[setting.Id] = setting;
        }
        // metadataFromController is only true when lines for at least one setting were
        // parsed — classic grbl's "error:NN" reply to $ES parses to nothing, so its
        // names/descriptions come from the catalog (flag false).
        var metadataFromController = metadata.Count > 0;

        // 3. Groups — $EG on grblHAL ENUMS boards, else the catalog's group tree.
        var groupLines = await _provider.GetSettingGroupLinesAsync();
        var wireGroups = groupLines
            .Select(GrblSettingsParser.ParseGroupLine)
            .Where(static g => g is not null)
            .Cast<GrblSettingGroup>()
            .ToList();
        var groupsFromController = wireGroups.Count > 0;
        var groups = groupsFromController ? wireGroups : CatalogGroups(_localization);
        // Defense in depth: a board replying garbage (e.g. classic grbl's "error:NN"
        // to the unsupported $EG) can leave zero parseable groups; falling back to the
        // catalog tree is always safe and keeps every setting on the HAL hierarchy.
        if (groups.Count == 0)
            groups = CatalogGroups(_localization);

        // 4. Merge values with metadata into the flat setting list.
        var settings = new List<GrblSetting>(values.Count);
        var controllerGroupIds = new HashSet<int>();
        foreach (var (id, value) in values)
        {
            GrblSetting? setting;
            if (metadata.TryGetValue(id, out var fromWire))
            {
                setting = fromWire;
                if (fromWire.GroupId > 0)
                    controllerGroupIds.Add(fromWire.GroupId);
            }
            else
            {
                setting = BuildFromCatalog(id, _localization);
            }

            if (setting is null)
            {
                // The board has a setting we know nothing about: show it as-is so
                // no value is hidden, with the key as a placeholder name.
                setting = new GrblSetting { Id = id, Name = $"${id}", GroupId = -1 };
            }

            setting.Value = value;
            _localization.ApplySettingStrings(setting);
            // The language file is the single source of truth for docs. Controller
            // $ES metadata carries no description, so prefer the embedded catalog one
            // (English base, superseded by any localized description from
            // ApplySettingStrings above) and reserve the lazy $SED fetch for ids the
            // catalog doesn't know (the view only asks when Description is still null).
            if (string.IsNullOrEmpty(setting.Description)
                && _localization.Settings.TryGetValue(id, out var def)
                && !string.IsNullOrEmpty(def.Description))
            {
                setting.Description = def.Description;
            }

            settings.Add(setting);
        }

        // A board can reference a group in its $ES metadata that it omits from $EG:
        // grblHAL 1.1f leaves out Dual axis (4), Spindle sync (7) and Spindle closed
        // loop (8) even though their settings exist. Those low ids are stable across
        // grblHAL versions, so name them from the catalog rather than dumping the
        // settings into "Ungrouped". Fill only controller-referenced ids: a setting
        // built from the catalog carries a catalog group id that need not exist on
        // this board (the current 1.1f tree uses Stepper=36/MPG=43/Axis=44, the
        // catalog uses the same ids).
        if (groupsFromController)
        {
            var present = groups.Select(static g => g.Id).ToHashSet();
            foreach (var groupId in controllerGroupIds.OrderBy(static id => id))
            {
                if (present.Contains(groupId) || !_localization.Groups.TryGetValue(groupId, out var definition))
                    continue;
                groups.Add(new GrblSettingGroup
                {
                    Id = definition.Id,
                    ParentId = definition.ParentId,
                    Name = definition.Name,
                });
                present.Add(groupId);
            }
        }

        // Localize display names once the source is settled: wire ($EG), demo and
        // catalog groups all arrive with English names and all pass the same guard.
        foreach (var group in groups)
            _localization.ApplyGroupStrings(group);

        // 5. Assemble the tree: drop groups with no settings and no children,
        //    order groups/settings by id, keep the Root group's children as the
        //    top level (Root itself is a container, not a displayed node).
        var topGroups = AssembleTree(groups, settings, _localization.Resolve("grblSettings.ungrouped", "Ungrouped"));

        return new GrblSettingsSnapshot(topGroups, settings, metadataFromController);
    }

    private static List<GrblSettingGroup> CatalogGroups(LocalizationService localization) =>
        localization.Groups.Values
            .OrderBy(static g => g.Id)
            .Select(static g => new GrblSettingGroup { Id = g.Id, ParentId = g.ParentId, Name = g.Name })
            .ToList();

    /// <summary>Build a setting from the embedded English catalog (classic fallback), or null if unknown.</summary>
    private static GrblSetting? BuildFromCatalog(int id, LocalizationService localization)
    {
        if (!localization.Settings.TryGetValue(id, out var def))
            return null;

        return new GrblSetting
        {
            Id = def.Id,
            GroupId = def.GroupId,
            Name = def.Name,
            EnglishName = def.Name,
            Unit = def.Unit,
            DataType = def.Type,
            Format = def.Format,
            Min = def.Min,
            Max = def.Max,
            RebootRequired = def.RebootRequired,
            AllowNull = def.AllowNull,
            Description = def.Description,
        };
    }

    private static IReadOnlyList<GrblSettingGroup> AssembleTree(
        IReadOnlyList<GrblSettingGroup> groups, IReadOnlyList<GrblSetting> settings, string ungroupedName)
    {
        var byId = groups.ToDictionary(static g => g.Id);

        // Attach settings to their groups; settings whose group is missing land in
        // a synthetic trailing "Ungrouped" node so nothing disappears.
        foreach (var setting in settings)
        {
            if (byId.TryGetValue(setting.GroupId, out var group))
                group.Settings.Add(setting);
            else
            {
                if (!byId.TryGetValue(SyntheticUngroupedId, out group))
                {
                    group = new GrblSettingGroup { Id = SyntheticUngroupedId, ParentId = 0, Name = ungroupedName };
                    byId[SyntheticUngroupedId] = group;
                    groups = groups.Append(group).ToList();
                }
                group.Settings.Add(setting);
            }
        }

        // Order settings within their group.
        foreach (var group in byId.Values)
            group.Settings.Sort(static (a, b) => a.Id.CompareTo(b.Id));

        // Wire parent → child first (parents may sort after their children by id,
        // so child attachment must not race the empty-group pass).
        foreach (var group in byId.Values)
        {
            if (group.ParentId != 0 && byId.TryGetValue(group.ParentId, out var parent))
                parent.Children.Add(group);
        }

        // Drop groups that hold nothing anywhere in their subtree and collect the
        // roots. This has to prune bottom-up: a parent sorts before its children, so
        // a single pass over id order visits the parent while its (empty) children
        // are still attached, keeps it, and then removes only the children — leaving
        // an empty group in the tree. On the Teensy 4.1 that showed up as empty
        // "Axis" (29 with 30..34) and "Encoders" (20 with 21) nodes.
        var roots = new List<GrblSettingGroup>();
        foreach (var group in byId.Values.OrderBy(static g => g.Id))
        {
            if (group.ParentId == 0)
            {
                if (group.Id != 0)
                    roots.Add(group); // Root (0) is the container; its children are the top level
            }
            else if (!byId.ContainsKey(group.ParentId))
            {
                roots.Add(group); // orphan parent → promote to top level
            }
        }

        roots = roots.Where(KeepBranch).OrderBy(static g => g.Id).ToList();
        return roots;
    }

    /// <summary>
    /// True when the branch keeps at least one setting, after recursively removing
    /// child groups that hold none. Child order is normalized to id order so the
    /// tree does not depend on the order the wire (or catalog) delivered groups in.
    /// </summary>
    private static bool KeepBranch(GrblSettingGroup group)
    {
        group.Children.RemoveAll(static child => !KeepBranch(child));
        group.Children.Sort(static (a, b) => a.Id.CompareTo(b.Id));
        return group.Settings.Count > 0 || group.Children.Count > 0;
    }

    private const int SyntheticUngroupedId = -1;
}
