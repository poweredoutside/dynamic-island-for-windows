using System.ComponentModel;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using Button = System.Windows.Controls.Button;
using DynamicIslandWin.Services;

namespace DynamicIslandWin;

public partial class MainWindow
{
    private readonly Dictionary<AiAgentHooks.Agent, DateTime> _agentCompletion = [];
    private DateTime _nextAgentCheck;
    private Button? _voiceAction;
    private Task? _voiceStartup;
    private string _voiceStatus = "Микрофон выключен";
    private string _voiceTranscriptText = "";

    private void RefreshAiAgentsPage()
    {
        AiGeminiTitle.Text = L("Голосовой ассистент · Gemini Live");
        AiGeminiKeyLabel.Text = L("API-ключ Gemini");
        AiGeminiGainLabel.Text = L("Громкость ИИ-ассистента");
        BtnAiGeminiSave.Content = L("Сохранить ключ");
        BtnAiGeminiDelete.Content = L("Удалить ключ");
        AiGeminiStatusText.Text = L(GeminiKeyStatus());
        RefreshGeminiLiveButtons();
        AiGeminiGainSlider.Value = _settings.GeminiGain;
        RefreshAgent(AiAgentHooks.Agent.Claude);
        RefreshAgent(AiAgentHooks.Agent.Codex);
    }

    private void RefreshAgent(AiAgentHooks.Agent agent)
    {
        var (button, status) = agent == AiAgentHooks.Agent.Claude
            ? (BtnAiClaude, AiClaudeStatusText) : (BtnAiCodex, AiCodexStatusText);
        try
        {
            bool enabled = AiAgentHooks.Configured(agent);
            if (enabled) _agentCompletion.TryAdd(agent, DateTime.UtcNow);
            else _agentCompletion.Remove(agent);
            button.IsEnabled = true;
            button.Content = L(enabled ? "Отключить" : "Подключить");
            status.Text = L(enabled
                ? "Хук уведомлений записан. Codex может запросить доверие через /hooks."
                : "Островок покажет уведомление, когда агент завершит ответ.");
            if (enabled && agent == AiAgentHooks.Agent.Claude)
                status.Text = L("Хук уведомлений записан. Проверьте его в /hooks.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or System.Security.SecurityException)
        {
            button.IsEnabled = false;
            button.Content = L("Подключить");
            status.Text = L("Не удалось прочитать настройки агента.");
        }
    }

    private void TickAiAgents()
    {
        var now = DateTime.UtcNow;
        if (_agentCompletion.Count == 0 || now < _nextAgentCheck) return;
        _nextAgentCheck = now.AddSeconds(3);
        foreach (var agent in _agentCompletion.Keys.ToArray())
        {
            try
            {
                var completed = AiAgentHooks.LastCompletion(agent);
                if (completed <= _agentCompletion[agent]) continue;
                _agentCompletion[agent] = completed;
                FeatureNotice(string.Format(L("{0} завершил ответ"), AiAgentHooks.Name(agent)), () =>
                {
                    ShowIsland();
                    MorphToState(IslandState.Settings);
                    NavAi_Click(NavAiBtn, new RoutedEventArgs());
                });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        }
    }

    private void AiGeminiSave_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(AiGeminiKeyBox.Password)) return;
        ChangeGeminiKey(AiGeminiKeyBox.Password);
    }

    private void AiGeminiDelete_Click(object sender, RoutedEventArgs e) => ChangeGeminiKey("");

    private static string GeminiKeyStatus() => GeminiKeyStore.HasSavedKey
        ? "Ключ сохранён в Диспетчере учётных данных Windows."
        : GeminiKeyStore.Read().Length > 0 ? "Используется ключ GEMINI_API_KEY." : "Ключ не задан. Можно использовать GEMINI_API_KEY.";

    private bool ChangeGeminiKey(string key)
    {
        try
        {
            GeminiKeyStore.Save(key);
            if (key.Length == 0) _ = StopGeminiLiveAsync();
            AiGeminiKeyBox.Clear();
            ReloadAssistantKey();
            SaveSettings();
            RefreshAiAgentsPage();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or Win32Exception or ArgumentException)
        {
            AiGeminiStatusText.Text = L("Не удалось изменить ключ Gemini.");
            return false;
        }
    }

    private async void AiGeminiLive_Click(object sender, RoutedEventArgs e)
    {
        OpenFeaturePage("chat");
        if (_voice == null) await StartGeminiLiveAsync(_settings.GeminiModel);
    }

    private void RefreshGeminiLiveButtons()
    {
        BtnAiGeminiLive.Content = L(_voice == null ? "Начать чат Gemini Live" : "Открыть чат Gemini Live");
        if (_voiceAction != null) _voiceAction.Content = L(_voice == null ? "Начать чат Gemini Live" : "Остановить голос");
        if (_voiceStatusText != null) _voiceStatusText.Text = L(_voiceStatus);
    }

    private async Task StartGeminiLiveAsync(string model)
    {
        if (_windowClosed || _voice != null) return;
        string key = GeminiKeyStore.Read();
        if (key.Length == 0)
        {
            _voiceStatus = "Добавьте API-ключ Gemini, чтобы начать чат.";
            RefreshGeminiLiveButtons();
            return;
        }

        _settings.GeminiModel = model.Trim();
        SaveSettings();
        var selected = SelectedGeminiVoice();
        var voice = new GeminiVoiceService { Gain = (float)_settings.GeminiGain };
        _voice = voice;
        _voiceStatus = "Подключаюсь к Gemini Live…";
        _voiceTranscriptText = "";
        if (_voiceTranscript != null) _voiceTranscript.Text = "";
        RefreshGeminiLiveButtons();
        voice.Status += message => Dispatcher.BeginInvoke(() =>
        {
            if (!ReferenceEquals(_voice, voice)) return;
            _voiceStatus = message;
            RefreshGeminiLiveButtons();
        });
        voice.Transcript += text => Dispatcher.BeginInvoke(() =>
        {
            if (!ReferenceEquals(_voice, voice)) return;
            _voiceTranscriptText = (_voiceTranscriptText + "\n" + text).Trim();
            if (_voiceTranscriptText.Length > 8000) _voiceTranscriptText = _voiceTranscriptText[^8000..];
            if (_voiceTranscript != null) _voiceTranscript.Text = _voiceTranscriptText;
        });
        voice.Ended += () => Dispatcher.BeginInvoke(new Action(async () =>
        {
            if (!ReferenceEquals(_voice, voice) || _voiceStartup?.IsCompletedSuccessfully != true) return;
            await StopGeminiLiveAsync(_voiceStatus == "Микрофон включён · разговор с Gemini"
                ? "Голосовой сеанс завершён сервером." : _voiceStatus);
        }));
        try
        {
            _voiceStartup = voice.StartAsync(key, _settings.GeminiModel, selected.Voice, selected.Style, _settings.GeminiSpeechLanguage);
            await _voiceStartup;
        }
        catch (Exception ex)
        {
            if (!ReferenceEquals(_voice, voice)) return;
            AppLog.Error("Start Gemini voice", ex);
            await StopGeminiLiveAsync("Не удалось начать разговор. Проверьте ключ, модель, голос, сеть и разрешение микрофона.");
        }
    }

    private async Task StopGeminiLiveAsync(string status = "Микрофон выключен")
    {
        if (_voice is not { } voice) return;
        Task? startup = _voiceStartup;
        _voice = null;
        _voiceStartup = null;
        voice.RequestStop();
        _voiceStatus = status;
        if (!_windowClosed) RefreshGeminiLiveButtons();
        try { if (startup != null) await startup; }
        catch (Exception) { } // Startup failure is handled by StartGeminiLiveAsync.
        await voice.DisposeAsync();
    }

    private void AiGeminiGain_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isLoadingSettings || _settings.GeminiGain == e.NewValue) return;
        _settings.GeminiGain = e.NewValue;
        if (_voice != null) _voice.Gain = (float)e.NewValue;
        SaveSettings();
    }

    private void AiClaude_Click(object sender, RoutedEventArgs e) => ToggleAgent(AiAgentHooks.Agent.Claude);
    private void AiCodex_Click(object sender, RoutedEventArgs e) => ToggleAgent(AiAgentHooks.Agent.Codex);

    private void ToggleAgent(AiAgentHooks.Agent agent)
    {
        try
        {
            AiAgentHooks.Toggle(agent);
            RefreshAgent(agent);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or System.Security.SecurityException)
        {
            var status = agent == AiAgentHooks.Agent.Claude ? AiClaudeStatusText : AiCodexStatusText;
            status.Text = L("Не удалось изменить настройки агента.");
        }
    }
}
