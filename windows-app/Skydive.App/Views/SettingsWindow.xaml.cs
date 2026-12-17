using System.Windows;
using System.Windows.Controls;
using Skydive.App.Services;
using Skydive.Core.Safety;
using Skydive.Win32;

namespace Skydive.App.Views;

public partial class SettingsWindow : Window
{
    private readonly SkydiveCoordinator _coordinator;

    public SettingsWindow(SkydiveCoordinator coordinator)
    {
        InitializeComponent();
        _coordinator = coordinator;
        LoadValues();
    }

    private void LoadValues()
    {
        var s = _coordinator.Settings;
        EngineCombo.SelectedIndex = s.Engine == EngineKind.AntigravityAcp ? 0 : 1;
        AgyStatusText.Text = _coordinator.AgyExe is not null
            ? $"Antigravity CLI detectado: {_coordinator.AgyExe}"
            : "Antigravity CLI (agy.exe) não encontrado no PATH ou em %USERPROFILE%\\.gemini\\bin.";

        DirectProviderBox.Text = s.DirectProvider;
        DeciderBox.Text = s.DirectDecider;
        LanguageBox.Text = s.Language;
        SttBox.Text = s.SttProvider;
        LiveProviderBox.Text = s.LiveProvider;

        DriveConsentCheck.IsChecked = s.DriveConsent;
        ConfirmationsCheck.IsChecked = s.ConfirmationsEnabled;
        StopOnMouseMoveCheck.IsChecked = s.StopOnMouseMove;
        SpeakRepliesCheck.IsChecked = s.SpeakReplies;

        GeminiKeyLabel.Text = KeyStatusLabel("GEMINI_API_KEY");
        OpenAiKeyLabel.Text = KeyStatusLabel("OPENAI_API_KEY");
        OpenRouterKeyLabel.Text = KeyStatusLabel("OPENROUTER_API_KEY");
        OpenCodeKeyLabel.Text = KeyStatusLabel("OPENCODE_API_KEY");
    }

    private string KeyStatusLabel(string envName)
    {
        if (_coordinator.Secrets.ContainsKey(envName)) return $"{envName} (salva no cofre DPAPI):";
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(envName))) return $"{envName} (detectada no ambiente do Windows):";
        return $"{envName} (não configurada):";
    }

    private void OnCancelClick(object sender, RoutedEventArgs e) => Close();

    private async void OnSaveClick(object sender, RoutedEventArgs e)
    {
        var updated = new AppSettings
        {
            Engine = (EngineCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() == "acp"
                ? EngineKind.AntigravityAcp : EngineKind.FreefallDirect,
            DefaultMode = _coordinator.CurrentMode,
            DirectProvider = DirectProviderBox.Text.Trim(),
            DirectDecider = DeciderBox.Text.Trim(),
            Language = LanguageBox.Text.Trim(),
            SttProvider = SttBox.Text.Trim(),
            LiveProvider = LiveProviderBox.Text.Trim(),
            DriveConsent = DriveConsentCheck.IsChecked == true,
            ConfirmationsEnabled = ConfirmationsCheck.IsChecked == true,
            StopOnMouseMove = StopOnMouseMoveCheck.IsChecked == true,
            SpeakReplies = SpeakRepliesCheck.IsChecked == true,
            AcpModel = _coordinator.Settings.AcpModel,
            AcpThoughtLevel = _coordinator.Settings.AcpThoughtLevel,
            BrainPort = _coordinator.Settings.BrainPort
        };

        var secrets = new Dictionary<string, string>(_coordinator.Secrets);
        void Put(string key, string val) { if (!string.IsNullOrWhiteSpace(val)) secrets[key] = val.Trim(); }
        Put("GEMINI_API_KEY", GeminiKeyBox.Password);
        Put("OPENAI_API_KEY", OpenAiKeyBox.Password);
        Put("OPENROUTER_API_KEY", OpenRouterKeyBox.Password);
        Put("OPENCODE_API_KEY", OpenCodeKeyBox.Password);

        IsEnabled = false;
        try
        {
            await _coordinator.ApplySettingsAsync(updated, secrets);
            Close();
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($"Erro ao aplicar configurações: {ex.Message}", "Skydive",
                MessageBoxButton.OK, MessageBoxImage.Error);
            IsEnabled = true;
        }
    }
}
