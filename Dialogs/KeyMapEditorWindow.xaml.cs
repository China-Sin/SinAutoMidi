using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;
using MidiAutoPlayer.Core;
using MidiAutoPlayer.Services;

namespace MidiAutoPlayer.Dialogs;

public sealed class EditableKeyRow
{
    public int MidiNote { get; set; }
    public string NoteLabel => KeyBinding.MidiNoteToName(MidiNote);
    public string KeyName { get; set; } = string.Empty;
}

public partial class KeyMapEditorWindow : Window
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly KeyMapPreset _source;
    private readonly ObservableCollection<EditableKeyRow> _rows = new();

    public KeyMapPreset? ResultPreset { get; private set; }

    public KeyMapEditorWindow(KeyMapPreset source, bool isDarkTheme = true)
    {
        InitializeComponent();
        _source = source;
        SourceInitialized += (_, _) =>
        {
            WindowBoundsHelper.SetImmersiveDarkTitleBar(new WindowInteropHelper(this).Handle, isDarkTheme);
        };

        TxtPresetName.Text = source.IsBuiltIn ? $"{source.Name} - 自定义" : source.Name;

        // Show full C3 (48) .. B5 (83) 36-semitone table
        for (int n = 48; n <= 83; n++)
        {
            source.TryGetBinding(n, out var b);
            _rows.Add(new EditableKeyRow
            {
                MidiNote = n,
                KeyName = b?.KeyName ?? string.Empty
            });
        }
        GridBindings.ItemsSource = _rows;
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private bool TryCollectBindings(out List<KeyBinding> bindings, out List<string> duplicateWarnings)
    {
        bindings = new List<KeyBinding>();
        duplicateWarnings = new List<string>();
        var keyOwner = new Dictionary<(ushort Vk, bool S, bool C, bool A), string>();

        foreach (var row in _rows)
        {
            if (string.IsNullOrWhiteSpace(row.KeyName)) continue;
            if (!KeyBinding.TryParseKeySpec(row.KeyName, out var vk, out var s, out var c, out var a, out var norm))
            {
                MessageBox.Show($"音符 {row.NoteLabel} 的按键格式无效：{row.KeyName}", "格式错误", MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }
            var specKey = (vk, s, c, a);
            if (keyOwner.TryGetValue(specKey, out var firstNote))
            {
                duplicateWarnings.Add($"按键「{norm}」同时绑定到了 {firstNote} 与 {row.NoteLabel}");
            }
            else
            {
                keyOwner[specKey] = row.NoteLabel;
            }
            bindings.Add(new KeyBinding
            {
                MidiNote = row.MidiNote,
                KeyName = norm,
                VkCode = vk,
                Shift = s,
                Ctrl = c,
                Alt = a
            });
        }

        if (bindings.Count == 0)
        {
            MessageBox.Show("至少需要配置 1 个有效按键映射。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        return true;
    }

    private void BtnImportJson_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "导入自定义键位方案 JSON",
            Filter = "键位方案 (*.json)|*.json|所有文件 (*.*)|*.*"
        };
        if (dlg.ShowDialog() != true) return;
        try
        {
            string json = File.ReadAllText(dlg.FileName);
            var imported = JsonSerializer.Deserialize<KeyMapPreset>(json, JsonOpts);
            if (imported == null || imported.Bindings == null || imported.Bindings.Count == 0)
            {
                MessageBox.Show("JSON 文件中未包含有效的键位映射。", "导入失败", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            imported.RebuildIndex();
            if (!string.IsNullOrWhiteSpace(imported.Name))
                TxtPresetName.Text = imported.Name.Trim();

            foreach (var row in _rows)
            {
                row.KeyName = imported.TryGetBinding(row.MidiNote, out var b) ? b.KeyName : string.Empty;
            }
            GridBindings.Items.Refresh();
            MessageBox.Show($"已成功导入 {imported.Bindings.Count} 个按键映射，确认无误后请点击「保存为自定义方案」。", "导入成功", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"读取 JSON 失败：{ex.Message}", "导入失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void BtnExportJson_Click(object sender, RoutedEventArgs e)
    {
        string name = TxtPresetName.Text.Trim();
        if (string.IsNullOrEmpty(name)) name = "自定义键位方案";
        if (!TryCollectBindings(out var bindings, out _)) return;

        var dlg = new SaveFileDialog
        {
            Title = "导出键位方案为 JSON",
            Filter = "键位方案 (*.json)|*.json",
            FileName = $"{name}.json"
        };
        if (dlg.ShowDialog() != true) return;
        try
        {
            var preset = new KeyMapPreset
            {
                Id = _source.IsBuiltIn ? $"custom_{Guid.NewGuid():N}"[..16] : _source.Id,
                Name = name,
                Description = $"自定义键位方案（共 {bindings.Count} 键）",
                TargetProcessNames = _source.TargetProcessNames.ToArray(),
                IsBuiltIn = false,
                Bindings = bindings
            };
            File.WriteAllText(dlg.FileName, JsonSerializer.Serialize(preset, JsonOpts));
            MessageBox.Show($"已导出键位方案到：\n{dlg.FileName}", "导出成功", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"导出 JSON 失败：{ex.Message}", "导出失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void BtnSave_Click(object sender, RoutedEventArgs e)
    {
        string name = TxtPresetName.Text.Trim();
        if (string.IsNullOrEmpty(name))
        {
            MessageBox.Show("请输入方案名称。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!TryCollectBindings(out var bindings, out var duplicateWarnings))
            return;

        if (duplicateWarnings.Count > 0)
        {
            string detail = string.Join("\n", duplicateWarnings.Take(8));
            if (duplicateWarnings.Count > 8)
                detail += $"\n…等共 {duplicateWarnings.Count} 处按键冲突";
            var confirm = MessageBox.Show(
                $"检测到重复按键映射，可能导致不同音符触发同一个键：\n\n{detail}\n\n仍要继续保存吗？",
                "按键冲突提示",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (confirm != MessageBoxResult.Yes) return;
        }

        string id = _source.IsBuiltIn ? $"custom_{Guid.NewGuid():N}"[..16] : _source.Id;
        var preset = new KeyMapPreset
        {
            Id = id,
            Name = name,
            Description = $"自定义键位方案（共 {bindings.Count} 键）",
            TargetProcessNames = _source.TargetProcessNames.ToArray(),
            IsBuiltIn = false,
            Bindings = bindings
        };
        preset.RebuildIndex();
        ResultPreset = preset;
        DialogResult = true;
        Close();
    }
}
