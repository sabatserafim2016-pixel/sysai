using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Speech.Synthesis;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;
using NAudio.Wave;
using Whisper.net;
using Whisper.net.Ggml;

namespace sysai
{
    public partial class Form1 : Form
    {
        private const string serverUrl = "https://workers.dev";

        private static readonly HttpClient client = new HttpClient() { Timeout = TimeSpan.FromSeconds(45) };
        private static readonly string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        private readonly string memFile = Path.Combine(appData, "sysai_memory.txt");
        private readonly string modelPath = Path.Combine(appData, "sysai_ggml_base.bin");

        private Dictionary<string, string> apps = new(StringComparer.OrdinalIgnoreCase);
        private List<object> chatHistory = new();
        private SpeechSynthesizer synth = new SpeechSynthesizer();

        private WhisperFactory? whisperFactory;
        private WhisperProcessor? whisperProcessor;
        private WaveInEvent? waveIn;
        private MemoryStream? audioStream;
        private WaveFileWriter? waveWriter;
        private bool isRecording = false, isBusy = false, isSpeaking = false;
        private DateTime lastVoiceTime = DateTime.MinValue, startVoiceTime = DateTime.MinValue;
        private float voiceThreshold = 0.04f;

        private Label lblStatus, lblHeard, lblSens;
        private TrackBar trkSensitivity;

        [DllImport("user32.dll")] private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

        public Form1()
        {
            InitializeComponent();
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "SysAI-Assistant/1.0");
            ScanApps();
            SetupUI();
            synth.SpeakCompleted += (s, e) => isSpeaking = false;
            this.Shown += async (s, e) => await InitLocalWhisperAndAudioAsync();
        }

        private void ScanApps()
        {
            var opts = new EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = true };
            string[] dirs = { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu), "Programs"), Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory) };
            foreach (var d in dirs)
            {
                try { if (Directory.Exists(d)) foreach (var f in Directory.EnumerateFiles(d, "*.lnk", opts)) apps.TryAdd(Path.GetFileNameWithoutExtension(f), f); } catch { }
            }
            apps["Калькулятор"] = "calc.exe"; apps["Блокнот"] = "notepad.exe"; apps["Диспетчер задач"] = "taskmgr.exe"; apps["Проводник"] = "explorer.exe";
        }

        private void SetupUI()
        {
            Text = "СИСТЕМА — Голосовой ИИ Ассистент"; Size = new Size(500, 310); StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.FromArgb(18, 18, 22); ForeColor = Color.FromArgb(244, 244, 245); FormBorderStyle = FormBorderStyle.FixedSingle; MaximizeBox = false;

            lblStatus = new Label() { Text = "⏳ Инициализация...", Location = new Point(20, 35), Size = new Size(450, 45), TextAlign = ContentAlignment.MiddleCenter, Font = new Font("Segoe UI", 13, FontStyle.Bold), ForeColor = Color.Gold };
            lblHeard = new Label() { Text = "Подготовка голосового движка...", Location = new Point(20, 90), Size = new Size(450, 80), TextAlign = ContentAlignment.MiddleCenter, Font = new Font("Segoe UI", 10, FontStyle.Italic), ForeColor = Color.Silver };

            lblSens = new Label() { Text = "Чувствительность микрофона: 4%", Location = new Point(25, 200), AutoSize = true, Font = new Font("Segoe UI", 9), ForeColor = Color.Gray };
            trkSensitivity = new TrackBar() { Location = new Point(220, 193), Width = 250, Minimum = 1, Maximum = 20, Value = 4, TickStyle = TickStyle.None };
            trkSensitivity.ValueChanged += (s, e) => { voiceThreshold = trkSensitivity.Value / 100f; lblSens.Text = $"Чувствительность микрофона: {trkSensitivity.Value}%"; };

            Controls.AddRange(new Control[] { lblStatus, lblHeard, lblSens, trkSensitivity });
        }
        private async Task InitLocalWhisperAndAudioAsync()
        {
            try
            {
                synth.SetOutputToDefaultAudioDevice(); synth.Rate = 1;
                foreach (var v in synth.GetInstalledVoices()) if (v.VoiceInfo.Culture.Name.StartsWith("ru")) { synth.SelectVoice(v.VoiceInfo.Name); break; }

                if (!File.Exists(modelPath))
                {
                    lblStatus.Text = "⬇️ Первый запуск: качаю голос (142 МБ)...";
                    lblHeard.Text = "Подождите 10-20 секунд, это делается только один раз";
                    string tempPath = modelPath + ".tmp";
                    using (var modelStream = await WhisperGgmlDownloader.Default.GetGgmlModelAsync(GgmlType.Base))
                    using (var fileWriter = File.OpenWrite(tempPath))
                    {
                        await modelStream.CopyToAsync(fileWriter);
                    }
                    File.Move(tempPath, modelPath, true);
                }

                lblStatus.Text = "⏳ Загрузка нейросети в память...";
                await Task.Run(() =>
                {
                    whisperFactory = WhisperFactory.FromPath(modelPath);
                    whisperProcessor = whisperFactory.CreateBuilder().WithLanguage("ru").Build();
                });

                waveIn = new WaveInEvent() { WaveFormat = new WaveFormat(16000, 1), BufferMilliseconds = 100 };
                waveIn.DataAvailable += OnAudioData;
                waveIn.StartRecording();

                lblStatus.Text = "🎙️ Свободные руки: скажите «Система...»";
                lblStatus.ForeColor = Color.MediumSpringGreen;
                lblHeard.Text = "Готов к работе! Просто назовите «Система» и команду";
            }
            catch (Exception ex)
            {
                lblStatus.Text = "❌ Ошибка запуска Whisper";
                lblStatus.ForeColor = Color.Salmon;
                lblHeard.Text = ex.Message;
            }
        }

        private void OnAudioData(object? sender, WaveInEventArgs e)
        {
            if (isBusy || isSpeaking || whisperProcessor == null) return;

            float maxVolume = 0;
            for (int i = 0; i < e.BytesRecorded; i += 2)
            {
                short sample = (short)((e.Buffer[i + 1] << 8) | e.Buffer[i]);
                float vol = Math.Abs(sample / 32768f);
                if (vol > maxVolume) maxVolume = vol;
            }

            if (!isRecording && maxVolume > voiceThreshold) Invoke(StartRecording);

            if (isRecording && waveWriter != null)
            {
                waveWriter.Write(e.Buffer, 0, e.BytesRecorded);
                if (maxVolume > voiceThreshold * 0.7f) lastVoiceTime = DateTime.Now;
                if ((DateTime.Now - lastVoiceTime).TotalSeconds > 1.2) Invoke(async () => await StopAndProcessLocalAsync());
            }
        }

        private void StartRecording()
        {
            if (isRecording || isBusy) return;
            isRecording = true;
            startVoiceTime = lastVoiceTime = DateTime.Now;
            lblStatus.Text = "👂 Слушаю вас..."; lblStatus.ForeColor = Color.Crimson;
            audioStream = new MemoryStream();
            waveWriter = new WaveFileWriter(audioStream, new WaveFormat(16000, 1));
        }

        private async Task StopAndProcessLocalAsync()
        {
            if (!isRecording || waveWriter == null || audioStream == null || whisperProcessor == null) return;
            isRecording = false;
            waveWriter.Flush();
            byte[] wavBytes = audioStream.ToArray();
            waveWriter.Dispose(); waveWriter = null;

            if ((DateTime.Now - startVoiceTime).TotalSeconds < 0.7)
            {
                lblStatus.Text = "🎙️ Свободные руки: скажите «Система...»";
                lblStatus.ForeColor = Color.MediumSpringGreen;
                return;
            }

            isBusy = true;
            lblStatus.Text = "🎧 Распознаю локально..."; lblStatus.ForeColor = Color.Gold;

            try
            {
                using var ms = new MemoryStream(wavBytes);
                StringBuilder sb = new StringBuilder();
                await foreach (var result in whisperProcessor.ProcessAsync(ms))
                {
                    sb.Append(result.Text);
                }

                string text = sb.ToString().Trim();
                if (string.IsNullOrWhiteSpace(text) || text.Length < 3) return;

                lblHeard.Text = $"Услышано: «{text}»";

                if (text.Contains("систем", StringComparison.OrdinalIgnoreCase))
                {
                    string cleanCmd = Regex.Replace(text, @"^.*?\bсистем[ауеы]?\b[\s,]*", "", RegexOptions.IgnoreCase).Trim();
                    if (string.IsNullOrEmpty(cleanCmd)) Speak("Слушаю вас.");
                    else await RunCommandAsync(cleanCmd);
                }
            }
            catch (Exception ex) { lblHeard.Text = "Ошибка: " + ex.Message; }
            finally
            {
                isBusy = false;
                lblStatus.Text = "🎙️ Свободные руки: скажите «Система...»";
                lblStatus.ForeColor = Color.MediumSpringGreen;
            }
        }

        private async Task RunCommandAsync(string cmd)
        {
            lblStatus.Text = "🧠 Думаю...";
            string reply = await AskAIAsync(cmd);
            string speech = Regex.Replace(reply, @"\[[A-Z]+:[^\]]+\]", "").Trim();
            lblHeard.Text = $"Вы: «{cmd}»\nСистема: {speech}"; Speak(speech);

            foreach (Match m in Regex.Matches(reply, @"\[([A-Z]+):([^\]]+)\]"))
                await ExecActionAsync(m.Groups[1].Value, m.Groups[2].Value.Trim());
        }

        private async Task ExecActionAsync(string act, string p)
        {
            try
            {
                if (act == "YT")
                {
                    string searchUrl = "https://youtube.com" + Uri.EscapeDataString(p);
                    string html = await client.GetStringAsync(searchUrl);
                    var match = Regex.Match(html, @"""videoId"":""([a-zA-Z0-9_-]{11})""");
                    Process.Start(new ProcessStartInfo(match.Success ? $"https://youtube.com{match.Groups[1].Value}" : searchUrl) { UseShellExecute = true });
                }
                else if (act == "MEM") File.AppendAllText(memFile, $"- {p}{Environment.NewLine}");
                else if (act == "URL") Process.Start(new ProcessStartInfo(p) { UseShellExecute = true });
                else if (act == "APP") { var f = apps.FirstOrDefault(x => x.Key.Contains(p, StringComparison.OrdinalIgnoreCase)); Process.Start(new ProcessStartInfo(!string.IsNullOrEmpty(f.Value) ? f.Value : p) { UseShellExecute = true }); }
                else if (act == "SYS")
                {
                    if (p == "VOL_UP") for (int i = 0; i < 5; i++) keybd_event(0xAF, 0, 0, UIntPtr.Zero);
                    if (p == "VOL_DOWN") for (int i = 0; i < 5; i++) keybd_event(0xAE, 0, 0, UIntPtr.Zero);
                    if (p == "MUTE") keybd_event(0xAD, 0, 0, UIntPtr.Zero);
                    if (p == "SCREENSHOT") { keybd_event(0x5B, 0, 0, UIntPtr.Zero); keybd_event(0x2C, 0, 0, UIntPtr.Zero); keybd_event(0x2C, 0, 2, UIntPtr.Zero); keybd_event(0x5B, 0, 2, UIntPtr.Zero); }
                }
            }
            catch { Speak($"Не удалось выполнить {p}"); }
        }

        private void Speak(string t) { if (!string.IsNullOrWhiteSpace(t)) { isSpeaking = true; synth.SpeakAsyncCancelAll(); synth.SpeakAsync(t); } }

        private async Task<string> AskAIAsync(string prompt)
        {
            string savedMem = File.Exists(memFile) ? File.ReadAllText(memFile) : "Пока пусто.";
            string sys = $"Ты голосовой ИИ-помощник Windows по имени Система. Отвечай кратко (1-2 фразы) для озвучки.\nПАМЯТЬ:\n{savedMem}\n\n" +
                         $"Команды (пиши в конце): [YT:видео], [MEM:факт], [URL:https://...], [APP:имя] (доступно: {string.Join(", ", apps.Keys.Take(60))}), [SYS:VOL_UP], [SYS:VOL_DOWN], [SYS:MUTE], [SYS:SCREENSHOT].";

            chatHistory.Add(new { role = "user", content = prompt });
            if (chatHistory.Count > 10) chatHistory.RemoveAt(0);
            var msgs = new List<object> { new { role = "system", content = sys } };
            msgs.AddRange(chatHistory);

            var body = new { messages = msgs };
            using var content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
            string workerHost = "royal-field-333b.sabatserafim2016" + ".workers.dev";
            using var res = await client.PostAsync("https://" + workerHost + "/chat", content);
            string rawJson = await res.Content.ReadAsStringAsync();

            if (!rawJson.TrimStart().StartsWith("{"))
                return $"Ошибка сервера ({res.StatusCode}): {rawJson.Substring(0, Math.Min(90, rawJson.Length))}";

            using var doc = JsonDocument.Parse(rawJson);
            if (doc.RootElement.TryGetProperty("error", out var err))
                return "Ошибка ИИ: " + err.ToString();

            string answer = doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? "";
            chatHistory.Add(new { role = "assistant", content = answer });
            return answer;
        }
    }
}
