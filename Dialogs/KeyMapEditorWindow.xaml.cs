using System.Collections.ObjectModel;
using System.Windows;
using MidiAutoPlayer.Core;

namespace MidiAutoPlayer.Dialogs;

public sealed class EditableKeyRow
{
    public int MidiNote { get; set; }
    public string NoteLabel => KeyBinding.MidiNoteToName(MidiNote);
    public string KeyName { get; set; } = string.Empty;
}

public partial class KeyMapEditorWindow : Window
{
    private readonly KeyMapPreset _source;
    private readonly ObservableCollection<EditableKeyRow> _rows = new();

    public KeyMapPreset? ResultPreset { get; private set; }

    public KeyMapEditorWindow(KeyMapPreset source)
    {
        InitializeComponent();
        _source = source;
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

    private void BtnSave_Click(object sender, RoutedEventArgs e)
    {
        string name = TxtPresetName.Text.Trim();
        if (string.IsNullOrEmpty(name))
        {
            MessageBox.Show("请输入方案名称。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var bindings = new List<KeyBinding>();
        foreach (var row in _rows)
        {
            if (string.IsNullOrWhiteSpace(row.KeyName)) continue;
            if (!KeyBinding.TryParseKeySpec(row.KeyName, out var vk, out var s, out var c, out var a, out var norm))
            {
                MessageBox.Show($"音符 {row.NoteLabel} 的按键格式无效：{row.KeyName}", "格式错误", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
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
            return;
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
