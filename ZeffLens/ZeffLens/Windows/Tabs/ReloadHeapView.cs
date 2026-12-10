using System;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using ZeffLens.Diagnostics;
using static ZeffLens.Windows.DiagnosticsWidgets;

namespace ZeffLens.Windows;

internal static class ReloadHeapView
{
    internal static void Draw(ReloadComparison comparison)
    {
        if (comparison.Before.Heap is not { } before || comparison.Before.Active is not { Context: var oldLoad })
            return;

        ImGui.Spacing();
        ImGui.TextUnformatted("Managed objects by load");
        string? error = comparison.After?.HeapError;
        if (error is not null)
            ImGui.TextColored(WarningColor, error);

        var after = comparison.After?.Heap;
        if (after is null)
        {
            if (error is null)
                ImGui.TextDisabled("Waiting for the after snapshot.");
            return;
        }

        using var table = ImRaii.Table("##ReloadHeap", 3, ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerV);
        if (!table)
            return;

        ImGui.TableSetupColumn("Snapshot");
        ImGui.TableSetupColumn("Load");
        ImGui.TableSetupColumn("Object bytes");
        ImGui.TableHeadersRow();

        Row($"Before ({FormatTime(before.TimestampUtc)})", oldLoad.Generation, ObjectBytes(before, oldLoad));
        var afterLabel = $"After ({FormatTime(after.TimestampUtc)})";
        var oldBytes = ObjectBytes(after, oldLoad);
        if (oldBytes is null && comparison.After?.Original is { Context.AssemblyLoadContextAlive: false })
            oldBytes = 0;
        Row(afterLabel, oldLoad.Generation, oldBytes);

        if (comparison.After?.Active is { Context: var newLoad })
            Row(afterLabel, newLoad.Generation, ObjectBytes(after, newLoad));

        static void Row(string label, int generation, long? bytes)
        {
            ImGui.TableNextRow();
            DrawTableCell(label);
            DrawTableCell($"Gen {generation}");
            DrawTableCell(bytes is { } size ? DiagnosticFormatting.FormatBytes(size) : "—");
        }
    }

    private static long? ObjectBytes(ManagedHeapCapture snapshot, PluginContextSnapshot load)
        => Array.Find(snapshot.Plugins, row => row.Load.Generation == load.Generation &&
            row.Load.ContextId == load.ContextId && row.Load.Plugin.Equals(load.InternalName, StringComparison.OrdinalIgnoreCase))?.Bytes;
}
