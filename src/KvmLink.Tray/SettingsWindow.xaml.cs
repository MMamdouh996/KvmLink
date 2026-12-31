using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using KvmLink.Core;
using KvmLink.Core.Config;
using KvmLink.Core.Net;
using KvmLink.Core.Protocol;

namespace KvmLink.Tray;

public partial class SettingsWindow : Window
{
    private readonly SettingsModel _model;
    private readonly AgentClient? _agent;
    private readonly ObservableCollection<SlaveRow> _parents = new();
    private readonly ObservableCollection<string> _targets = new();
    private readonly DispatcherTimer _findTimeout = new() { Interval = TimeSpan.FromSeconds(6) };
    private string _saved;
    private bool _replaceBadFile;

    public SettingsWindow(SettingsModel model, AgentClient? agent)
    {
        InitializeComponent();
        _model = model;
        _agent = agent;

        RoleBox.ItemsSource = Enum.GetValues<Role>();
        CreditText.Text = $"KvmLink {AppInfo.Version}  ·  {AppInfo.Credit}";
        EdgeKeyBox.ItemsSource = Enum.GetValues<EdgeKey>();
        EdgeColumn.ItemsSource = ScreenEdgeExtensions.All;
        ParentColumn.ItemsSource = _parents;
        TargetColumn.ItemsSource = _targets;
        // Keep an unusual value from the file selectable.
        ReturnMonitorBox.ItemsSource = new[] { "Middle", "Primary", "1", "2", "3", "4", "5", "6", model.Config.Master.ReturnMonitor }.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        PathText.Text = $"Settings file: {ConfigStore.DefaultPath}";
        RefreshChoices();
        DataContext = model;
        Layout_.Attach(model.Slaves);
        Layout_.Selected += row => SlavesGrid.SelectedItem = row;
        model.Slaves.CollectionChanged += (_, _) => RefreshChoices();
        foreach (var s in model.Slaves) s.PropertyChanged += OnSlaveChanged;

        if (agent is not null) agent.Discovered += OnDiscovered;
        _findTimeout.Tick += (_, _) => EndSearch("No answer from the agent. Is it running?");
        _saved = model.Snapshot();
        if (model.LoadError is not null)
        {
            _replaceBadFile = true;
            SaveStatus.Text = "The settings file could not be read. These are default settings; the old file is kept as config.json.bad when you save.";
            SaveStatus.ToolTip = model.LoadError;
        }
    }

    // ---- Slaves ----

    private void OnSlaveChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SlaveRow.Name)) RefreshChoices();
    }

    /// <summary>Adds and removes single items: clearing the lists would also clear the choices made in the tables.</summary>
    private void RefreshChoices()
    {
        Sync(_parents, _model.Slaves.Prepend(SettingsModel.ThisPc).ToList());

        // A macro that types on a renamed slave follows the new name.
        var fixedTargets = new[] { MacroEntry.TargetActive, MacroEntry.TargetAll, MacroEntry.TargetMaster };
        var names = fixedTargets.Concat(_model.Slaves.Select(s => s.Name)).Distinct().ToList();
        var gone = _targets.Where(t => !names.Contains(t)).ToList();
        var added = names.Where(n => !_targets.Contains(n)).ToList();
        if (gone.Count == 1 && added.Count == 1)
        {
            var users = _model.Macros.Where(m => m.Target == gone[0]).ToList();
            _targets.Add(added[0]);
            foreach (var m in users) m.Target = added[0];
        }
        Sync(_targets, names);
    }

    private static void Sync<T>(ObservableCollection<T> list, List<T> want) where T : notnull
    {
        foreach (var x in list.Where(x => !want.Contains(x)).ToList()) list.Remove(x);
        foreach (var x in want.Where(x => !list.Contains(x)).ToList()) list.Add(x);
    }

    private void Added(SlaveRow row)
    {
        row.PropertyChanged += OnSlaveChanged;
        SlavesGrid.SelectedItem = row;
        SlavesGrid.ScrollIntoView(row);
    }

    private void AddSlave_Click(object sender, RoutedEventArgs e) => Added(_model.AddSlave());

    private void RemoveSlave_Click(object sender, RoutedEventArgs e)
    {
        if (SlavesGrid.SelectedItem is not SlaveRow row) return;
        SlavesGrid.CancelEdit();
        row.PropertyChanged -= OnSlaveChanged;
        _model.RemoveSlave(row);
    }

    private void Find_Click(object sender, RoutedEventArgs e)
    {
        if (_agent?.Send(new AgentCommand(AgentCommand.Discover)) != true) { FindStatus.Text = "The agent is not running on this PC."; return; }
        FindButton.IsEnabled = false;
        FindStatus.Text = "Searching…";
        _findTimeout.Start();
    }

    private void EndSearch(string text)
    {
        _findTimeout.Stop();
        FindButton.IsEnabled = true;
        FindStatus.Text = text;
    }

    private void OnDiscovered(List<DiscoveredPeer> found) => Dispatcher.BeginInvoke(() =>
    {
        if (FindButton.IsEnabled) return; // not our search
        bool Known(DiscoveredPeer p) => _model.Slaves.Any(s =>
            s.Host.Trim().Equals(p.Name, StringComparison.OrdinalIgnoreCase) || s.Host.Trim() == p.Address || s.Name.Equals(p.Name, StringComparison.OrdinalIgnoreCase));

        var slaves = found.Where(p => p.Role == Role.Slave).ToList();
        var fresh = slaves.Where(p => !Known(p)).ToList();
        // The name is used, not the address: addresses change when the router hands out new ones.
        foreach (var p in fresh) Added(_model.AddSlave(p.Name, p.Name, p.Port));

        var text = new StringBuilder(fresh.Count > 0 ? $"Added {string.Join(", ", fresh.Select(p => p.Name))}."
            : slaves.Count > 0 ? "No new slaves." : "No slaves found. Is KvmLink running there with the role Slave?");
        var other = slaves.Where(p => !p.SameSecret).Select(p => p.Name).ToList();
        if (other.Count > 0) text.Append($" Different secret on {string.Join(", ", other)}.");
        var masters = found.Where(p => p.Role == Role.Master).Select(p => p.Name).ToList();
        if (masters.Count > 0) text.Append($" Set up as master: {string.Join(", ", masters)}.");
        EndSearch(text.ToString());
    });

    // ---- Macros ----

    private void AddMacro_Click(object sender, RoutedEventArgs e)
    {
        int n = 1;
        while (_model.Macros.Any(m => m.Name.Equals($"Macro {n}", StringComparison.OrdinalIgnoreCase))) n++;
        var row = new MacroRow { Name = $"Macro {n}" };
        _model.Macros.Add(row);
        MacrosGrid.SelectedItem = row;
    }

    private void MacrosGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, MacrosGrid)) ScriptBox.IsEnabled = MacrosGrid.SelectedItem is not null; // not from the target list inside
    }

    private void RemoveMacro_Click(object sender, RoutedEventArgs e)
    {
        if (MacrosGrid.SelectedItem is not MacroRow row) return;
        MacrosGrid.CancelEdit();
        _model.Macros.Remove(row);
    }

    // ---- Secret ----

    private void GenerateSecret_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, "Create a new secret? The other PCs can only connect again after you enter it there too.", "KvmLink",
                MessageBoxButton.OKCancel, MessageBoxImage.Question) == MessageBoxResult.OK)
            _model.Secret = KvmConfig.GenerateSecret();
    }

    private void CopySecret_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var data = new DataObject(DataFormats.UnicodeText, _model.Secret);
            // Keeps it out of clipboard histories and out of KvmLink's own clipboard sharing.
            data.SetData("ExcludeClipboardContentFromMonitorProcessing", new MemoryStream(new byte[4]));
            Clipboard.SetDataObject(data, copy: true);
            SaveStatus.Text = "Secret copied.";
        }
        catch (COMException) { SaveStatus.Text = "The clipboard is in use by another program. Try again."; }
    }

    // ---- Save and close ----

    private void Save_Click(object sender, RoutedEventArgs e) => Save();

    private bool Save()
    {
        SlavesGrid.CommitEdit(DataGridEditingUnit.Row, true);
        MacrosGrid.CommitEdit(DataGridEditingUnit.Row, true);

        var issues = _model.Apply();
        var errors = issues.Where(i => i.IsError).Select(i => "• " + i.Message).ToList();
        if (errors.Count > 0)
        {
            MessageBox.Show(this, "Please correct this first:\n\n" + string.Join("\n", errors), "KvmLink", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        if (issues.Count > 0 && MessageBox.Show(this, string.Join("\n\n", issues.Select(i => i.Message)) + "\n\nSave anyway?", "KvmLink",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return false;

        try
        {
            if (_replaceBadFile && File.Exists(ConfigStore.DefaultPath)) File.Copy(ConfigStore.DefaultPath, ConfigStore.DefaultPath + ".bad", overwrite: true);
            ConfigStore.Save(_model.Config);
            _replaceBadFile = false;
            _saved = _model.Snapshot();
            SaveStatus.Text = $"Saved at {DateTime.Now:T}. The agent uses the new settings now.";
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            MessageBox.Show(this,
                $"No permission to write {ConfigStore.DefaultPath}.\n\nRun install.ps1 as administrator (it gives users write access), or start this app as administrator.",
                "KvmLink", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "KvmLink", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        return false;
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_model.Snapshot() == _saved) return;
        var answer = MessageBox.Show(this, "Save your changes?", "KvmLink", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        e.Cancel = answer == MessageBoxResult.Cancel || answer == MessageBoxResult.Yes && !Save();
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        _findTimeout.Stop();
        if (_agent is not null) _agent.Discovered -= OnDiscovered;
    }

    // ---- Status ----

    public void UpdateStatus(AgentStatus? s)
    {
        var sb = new StringBuilder();
        sb.AppendLine(TrayIcon.Describe(s));
        sb.AppendLine();
        if (s is null) sb.AppendLine("Start the KvmLink service (or run KvmLink.Agent.exe -console) on this PC.");
        else
        {
            sb.AppendLine($"Machine : {s.Machine}");
            sb.AppendLine($"Role    : {s.Role}");
            sb.AppendLine($"Last    : {s.LastEvent ?? "-"}");
            sb.AppendLine();
            foreach (var p in s.Peers)
            {
                sb.Append($"{(p.Connected ? "[online] " : "[offline]")} {p.Name,-16} {p.Host,-18}");
                if (p.LatencyMs is { } ms) sb.Append(string.Create(CultureInfo.InvariantCulture, $" {ms,6:0.0} ms  mouse over {(p.Udp ? "UDP" : "TCP")}"));
                sb.AppendLine(p.Error is null ? "" : $" {p.Error}");
            }
        }
        StatusText.Text = sb.ToString();
    }
}
