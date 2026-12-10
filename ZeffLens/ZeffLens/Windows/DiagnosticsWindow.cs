using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using ZeffLens.Configuration.Persistence;
using ZeffLens.Diagnostics;

namespace ZeffLens.Windows;

public sealed class DiagnosticsWindow : Window
{
    private readonly PluginFilter _filter = new();
    private readonly MemoryDiagnosticsService _diagnostics;
    private readonly PerformanceTab _performance;
    private readonly MemoryTab _memory;
    private readonly AddonTab _addons;
    private readonly ReloadsTab _reloads;
    private readonly ContextsTab _contexts;
    private readonly ResourcesTab _resources;
    private readonly SettingsTab _settings;

    public DiagnosticsWindow(MemoryDiagnosticsService diagnostics) : base("ZeffLens###ZeffLensDiagnostics")
    {
        _diagnostics = diagnostics;
        _performance = new PerformanceTab(diagnostics);
        _memory = new MemoryTab(diagnostics);
        _addons = new AddonTab(diagnostics);
        _reloads = new ReloadsTab(diagnostics, _filter);
        _contexts = new ContextsTab(diagnostics, _filter, OpenHeap);
        _resources = new ResourcesTab(diagnostics, _filter);
        _settings = new SettingsTab(diagnostics);
        Size = new Vector2(980, 680);
        SizeCondition = ImGuiCond.FirstUseEver;
    }

    internal void OpenReloadComparison()
    {
        _reloads.FocusRequested = true;
        IsOpen = true;
    }

    private void OpenHeap(HeapLoad load, bool findRoots)
    {
        _memory.OpenHeap(load, findRoots);
        _memory.FocusRequested = true;
    }

    public override void Draw()
    {
        var settings = PluginState.Config.Diagnostics;
        var exclude = settings.ExcludeCustomRepoPlugins;
        if (ImGui.Checkbox("Hide CRP plugins", ref exclude))
        {
            settings.ExcludeCustomRepoPlugins = exclude;
            if (_diagnostics.GetPluginVisibility()?.Includes(_filter.Text) == false)
                _filter.Text = string.Empty;
            ConfigRepository.Save(PluginState.Config);
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Hide custom-repo plugins in the window and exports.");

        using var tabs = ImRaii.TabBar("##ZeffLensDiagnosticsTabs");
        if (!tabs)
            return;

        using (var tab = ImRaii.TabItem("Performance"))
        {
            if (tab)
                _performance.Draw();
        }

        var memoryFlags = _memory.FocusRequested ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None;
        using (var tab = ImRaii.TabItem("Memory", memoryFlags))
        {
            if (tab)
            {
                _memory.FocusRequested = false;
                _memory.Draw();
            }
        }

        using (var tab = ImRaii.TabItem("Atk Addons"))
        {
            if (tab)
                _addons.Draw();
        }

        var reloadFlags = _reloads.FocusRequested ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None;
        using (var tab = ImRaii.TabItem("Reloads", reloadFlags))
        {
            if (tab)
                _reloads.Draw();
        }

        using (var tab = ImRaii.TabItem("Contexts"))
        {
            if (tab)
                _contexts.Draw();
        }

        using (var tab = ImRaii.TabItem("Resources"))
        {
            if (tab)
                _resources.Draw();
        }

        using (var tab = ImRaii.TabItem("Settings"))
        {
            if (tab)
                _settings.Draw();
        }
    }
}
