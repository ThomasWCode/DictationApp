using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using DictationApp.Core.Abstractions;
using DictationApp.Core.Cleanup;
using DictationApp.Core.Settings;
using DictationApp.Windows.Hotkey;
using Microsoft.Win32;

namespace DictationApp.Settings;

public partial class SettingsWindow : Window
{
    private readonly SettingsViewModel _viewModel;
    private readonly Shell _shell;
    private readonly HotkeyService _hotkeys;
    private readonly HashSet<int> _chordKeysDown = [];
    private readonly List<int> _chordRecorded = [];

    public SettingsWindow(SettingsViewModel viewModel, Shell shell, HotkeyService hotkeys)
    {
        _viewModel = viewModel;
        _shell = shell;
        _hotkeys = hotkeys;
        DataContext = viewModel;
        InitializeComponent();
        SetOptions<Tone>(ToneColumn);
        SetOptions<CleanupLevel>(LevelColumn);
        SetOptions<PasteMode>(PasteColumn);
        viewModel.RequestClose += Close;
        Closed += (_, _) =>
        {
            viewModel.StopMicTest();
            viewModel.Detach();
            _hotkeys.ObserveOnly = false;
        };

        // Recording a chord that includes the current one must not start a dictation meanwhile.
        ChordBox.GotKeyboardFocus += (_, _) => _hotkeys.ObserveOnly = true;
        ChordBox.LostKeyboardFocus += (_, _) => _hotkeys.ObserveOnly = false;
    }

    private static void SetOptions<T>(DataGridComboBoxColumn column) where T : struct, Enum
    {
        column.DisplayMemberPath = "Key";
        column.SelectedValuePath = "Value";
        column.ItemsSource = Enum.GetValues<T>().Select(v => new KeyValuePair<string, T?>(v.ToString(), v))
            .Prepend(new KeyValuePair<string, T?>("Inherit", null)).ToArray();
    }

    private void Rules_OnCellEditEnding(object sender, DataGridCellEditEndingEventArgs e)
    {
        if (e.Column == ProcessColumn || e.Column == UrlColumn)
        {
            Dispatcher.BeginInvoke(() => _viewModel.RefreshPreviewTarget());
        }
    }

    private void ApiKeyBox_OnPasswordChanged(object sender, RoutedEventArgs e) => _viewModel.ApiKey = ApiKeyBox.Password;

    private void OpenAiKeyBox_OnPasswordChanged(object sender, RoutedEventArgs e) => _viewModel.OpenAiApiKey = OpenAiKeyBox.Password;

    private void AnthropicKeyBox_OnPasswordChanged(object sender, RoutedEventArgs e) => _viewModel.AnthropicApiKey = AnthropicKeyBox.Password;

    private void GitHubTokenBox_OnPasswordChanged(object sender, RoutedEventArgs e) => _viewModel.GitHubToken = GitHubTokenBox.Password;

    /// <summary>
    /// Chord recorder: keys held together are collected until the last one is released, then the chord is
    /// written as text. Typing the name by hand still works because the TextBox stays editable.
    /// </summary>
    private void ChordBox_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.Tab or Key.Escape or Key.Enter)
        {
            return;
        }

        var vk = HotkeyChord.Normalise(KeyInterop.VirtualKeyFromKey(key));
        if (vk == 0)
        {
            return;
        }

        e.Handled = true;
        if (_chordKeysDown.Count == 0)
        {
            _chordRecorded.Clear();
        }

        if (_chordKeysDown.Add(vk) && !_chordRecorded.Contains(vk) && _chordRecorded.Count < HotkeyChord.MaxKeys)
        {
            _chordRecorded.Add(vk);
        }

        try
        {
            ChordBox.Text = new HotkeyChord(_chordRecorded).ToString();
        }
        catch (ArgumentException)
        {
        }
    }

    private void ChordBox_OnPreviewKeyUp(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var vk = HotkeyChord.Normalise(KeyInterop.VirtualKeyFromKey(key));
        _chordKeysDown.Remove(vk);
        if (vk != 0)
        {
            e.Handled = true;
        }
    }

    private void NewTerm_OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            _viewModel.AddTermCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void CorrectLast_OnClick(object sender, RoutedEventArgs e) => _shell.ShowCorrection();

    private void Export_OnClick(object sender, RoutedEventArgs e)
    {
        var file = new SaveFileDialog { FileName = "dictation-profile.json", Filter = "Dictation profile (*.json)|*.json" };
        if (file.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            File.WriteAllText(file.FileName, WritingProfile.Export(_viewModel.Dictionary, _viewModel.Replacements, _viewModel.AppRules));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            MessageBox.Show(this, ex.Message, "Could not export profile");
        }
    }

    private void Import_OnClick(object sender, RoutedEventArgs e)
    {
        var file = new OpenFileDialog { Filter = "Dictation profile (*.json)|*.json" };
        if (file.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            if (!CorrectionPairs.IsValid(_viewModel.Replacements))
            {
                MessageBox.Show(this, "Fix any incomplete corrections before importing.", "DictationApp");
                return;
            }

            var result = WritingProfile.Import(File.ReadAllText(file.FileName), _viewModel.Dictionary, _viewModel.Replacements, _viewModel.AppRules);
            _viewModel.Replacements = result.Replacements;
            Terms.Items.Refresh();
            MessageBox.Show(this, $"Merged terms and replaced matching corrections and rules. Skipped {result.Skipped} unsupported targets. Choose Save to keep these changes.", "DictationApp");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            MessageBox.Show(this, ex.Message, "Could not import profile");
        }
    }
}
