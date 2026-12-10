using System;
using System.Linq;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using ZeffLens.Diagnostics;
using static ZeffLens.Windows.DiagnosticsWidgets;

namespace ZeffLens.Windows;

internal sealed class ContextsTab(MemoryDiagnosticsService diagnostics, PluginFilter filter, Action<HeapLoad, bool> openHeap)
{
    private readonly RowView<PluginContextSnapshot> _contextRows = new();
    private PluginContextSnapshot[]? _retainedSource;
    private RetainedPlugin[] _retained = [];

    public void Draw()
    {
        filter.DrawSearch();
        var source = diagnostics.GetPluginContexts();
        var visibility = diagnostics.GetPluginVisibility();
        source = visibility?.Contexts(source) ?? source;
        DrawRetainedLoads(source);
        var contexts = _contextRows.Filter(source, filter.Text, filter.Matches);

        if (contexts.Length == 0)
        {
            ImGui.TextUnformatted("No matching contexts.");
            return;
        }

        using var table = ImRaii.Table("##PluginLoadContexts", 9, SortableTableFlags);
        if (!table)
            return;

        ImGui.TableSetupColumn("Status", ImGuiTableColumnFlags.DefaultSort | ImGuiTableColumnFlags.PreferSortDescending);
        ImGui.TableSetupColumn("Plugin");
        ImGui.TableSetupColumn("Gen", ImGuiTableColumnFlags.PreferSortDescending);
        ImGui.TableSetupColumn("Load ID");
        ImGui.TableSetupColumn("GC checks", ImGuiTableColumnFlags.PreferSortDescending);
        ImGui.TableSetupColumn("Assemblies", ImGuiTableColumnFlags.PreferSortDescending);
        ImGui.TableSetupColumn("Last seen", ImGuiTableColumnFlags.PreferSortDescending);
        ImGui.TableSetupColumn("Unloaded", ImGuiTableColumnFlags.PreferSortDescending);
        ImGui.TableSetupColumn("Reason");
        ImGui.TableHeadersRow();

        contexts = _contextRows.Sort(static (context, column) => column switch
        {
            0 => GetContextStatusRank(context),
            1 => context.InternalName,
            2 => context.Generation,
            3 => context.ContextId,
            4 => context.ForcedGcChecks,
            5 => context.AssemblyCount,
            6 => context.LastSeenUtc,
            7 => context.RetiredUtc,
            8 => context.RetiredReason,
            _ => context.InternalName,
        });

        DrawClippedRows(contexts, context => DrawContextRow(context, visibility is null));
    }

    private void DrawContextRow(PluginContextSnapshot context, bool showRoots)
    {
        using var loadId = ImRaii.PushId(context.ContextId);
        using var generationId = ImRaii.PushId(context.Generation);
        ImGui.TableNextRow();
        ImGui.TableNextColumn();

        if (context.SuspectedRetainedAfterUnload)
            ImGui.TextColored(ErrorColor, "Alive after GC");
        else if (context.IsRetired && context.AssemblyLoadContextAlive)
            ImGui.TextColored(WarningColor, "Old load");
        else if (context.IsRetired)
            ImGui.TextColored(NeutralColor, "Collected");
        else
            ImGui.TextUnformatted("Loaded");

        DrawTableCell(context.InternalName);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip($"{context.Name}\nRight-click for heap options.");

        using (var menu = ImRaii.ContextPopupItem("##ContextActions"))
        {
            if (menu)
                DrawLoadMenu(context, showRoots);
        }

        DrawTableCell(context.Generation.ToString());
        DrawTableCell($"0x{context.ContextId:X}");
        DrawTableCell(context.ForcedGcChecks.ToString());
        DrawTableCell(context.AssemblyCount > 0 ? context.AssemblyCount.ToString() : "—");
        if (ImGui.IsItemHovered() && context.AssemblyNames.Length > 0)
            ImGui.SetTooltip(string.Join("\n", context.AssemblyNames));

        DrawTableCell(FormatTime(context.LastSeenUtc));
        DrawTableCell(context.RetiredUtc is { } time ? FormatTime(time) : "—");
        DrawTableCell(LoadReason(context.RetiredReason));
        if (context.RetiredReason is { } reason && ImGui.IsItemHovered())
            ImGui.SetTooltip(reason);
    }

    private void DrawLoadMenu(PluginContextSnapshot context, bool showRoots)
    {
        var load = new HeapLoad(context.InternalName, context.Generation, context.ContextId);
        if (ImGui.MenuItem("Copy load ID"))
            ImGui.SetClipboardText($"0x{context.ContextId:X}");
        if (ImGui.MenuItem("View in Memory"))
            openHeap(load, false);

        var canFindRoots = showRoots && context.AssemblyLoadContextAlive && diagnostics.CanRunMemoryAction;
        if (ImGui.MenuItem("Find GC roots", default, false, canFindRoots))
            openHeap(load, true);
        if (!showRoots && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip("Turn off Hide CRP plugins to show root paths.");
    }

    private static string LoadReason(string? reason)
        => reason?.StartsWith("Observed replacement", StringComparison.Ordinal) == true ? "Replaced" : reason ?? "—";

    private void DrawRetainedLoads(PluginContextSnapshot[] source)
    {
        if (!ImGui.CollapsingHeader("Old loads still around", ImGuiTreeNodeFlags.DefaultOpen))
            return;

        if (!ReferenceEquals(_retainedSource, source))
        {
            _retainedSource = source;
            _retained = RankRetainedLoads(source);
        }

        var busy = !diagnostics.CanRunMemoryAction || _retained.Length == 0;
        using (ImRaii.Disabled(busy))
        {
            if (ImGui.Button("Run full GC"))
                ImGui.OpenPopup(MemoryTab.CollectionTitle(trim: false));
        }
        if (MemoryTab.DrawCollectionConfirmation(busy, trim: false))
            diagnostics.ReleaseWorkingMemory(trim: false);

        if (_retained.Length == 0)
        {
            ImGui.SameLine();
            ImGui.TextDisabled("No old loads found.");
            ImGui.Spacing();
            return;
        }

        using (var table = ImRaii.Table("##RetainedLoads", 3, ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerV))
        {
            if (table)
            {
                ImGui.TableSetupColumn("Plugin");
                ImGui.TableSetupColumn("Old loads alive", ImGuiTableColumnFlags.WidthFixed, 120);
                ImGui.TableSetupColumn("Alive after GC", ImGuiTableColumnFlags.WidthFixed, 120);
                ImGui.TableHeadersRow();

                DrawClippedRows(_retained, row =>
                {
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    if (ImGui.Selectable(row.Name, filter.Text.Equals(row.Name, StringComparison.OrdinalIgnoreCase)))
                        filter.Text = row.Name;
                    DrawTableCell(row.Alive.ToString());
                    ImGui.TableNextColumn();
                    ImGui.TextColored(row.AfterGc > 0 ? WarningColor : NeutralColor, row.AfterGc.ToString());
                });
            }
        }

        ImGui.Spacing();
    }

    private static RetainedPlugin[] RankRetainedLoads(PluginContextSnapshot[] contexts)
        => contexts.Where(context => context.IsRetired && context.AssemblyLoadContextAlive)
            .GroupBy(context => context.InternalName, StringComparer.OrdinalIgnoreCase)
            .Select(plugin => new RetainedPlugin(plugin.Key, plugin.Count(), plugin.Count(context => context.SuspectedRetainedAfterUnload)))
            .OrderByDescending(plugin => plugin.AfterGc)
            .ThenByDescending(plugin => plugin.Alive)
            .ThenBy(plugin => plugin.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private readonly record struct RetainedPlugin(string Name, int Alive, int AfterGc);
}
