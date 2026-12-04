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
        private static readonly HttpClient client = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(45)
        };

        private static readonly string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        private readonly string memFile = Path.Combine(appData, "sysai_memory.txt");
        private readonly string modelPath = Path.Combine(appData, "sysai_ggml_base.bin");

        private readonly Dictionary<string, string> apps = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<object> chatHistory = new();
        private readonly SpeechSynthesizer synth = new SpeechSynthesizer();
        private readonly object audioLock = new();

        private WhisperFactory? whisperFactory;
        private WhisperProcessor? whisperProcessor;
        private WaveInEvent? waveIn;
        private MemoryStream? audioStream;
        private WaveFileWriter? waveWriter;

        private bool isRecording;
        private bool isBusy;
        private bool isSpeaking;
        private bool isStopping;
        private bool isDisposing;
        private DateTime lastVoiceTime = DateTime.MinValue;
        private DateTime startVoiceTime = DateTime.MinValue;
        private float voiceThreshold = 0.04f;

        private Label lblStatus = null!;
        private Label lblHeard = null!;
        private Label lblSens = null!;
        private TrackBar trkSensitivity = null!;

        [DllImport("user32.dll")]
        private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

        public Form1()
        {
            InitializeComponent();
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "SysAI-Assistant/1.0");
            ScanApps();
            SetupUI();

            synth.SpeakCompleted += (_, _) => isSpeaking = false;
            Shown += async (_, _) => await InitLocalWhisperAndAudioAsync();
            FormClosing += (_, _) => CleanupAudio();
        }

        private void ScanApps()
        {
            var options = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                RecurseSubdirectories = true
            };

            string[] dirs =
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu), "Programs"),
                Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)
            };

            foreach (string dir in dirs)
            {
                try
                {
                    if (!Directory.Exists(dir)) continue;

                    foreach (string file in Directory.EnumerateFiles(dir, "*.lnk", options))
                        apps.TryAdd(Path.GetFileNameWithoutExtension(file), file);
                }
                catch
                {
                    // The program should still work when a start-menu directory is unavailable.
                }
            }

            apps["Калькулятор"] = "calc.exe";
            apps["Блокнот"] = "notepad.exe";
            apps["Диспетчер задач"] = "taskmgr.exe";
            apps["Проводник"] = "explorer.exe";
        }

        private void SetupUI()
        {
            Text = "СИСТЕМА — Голосовой ИИ Ассистент";
            Size = new Size(500, 310);
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.FromArgb(18, 18, 22);
            ForeColor = Color.FromArgb(244, 244, 245);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;

            lblStatus = new Label
            {
                Text = "⏳ Инициализация...",
                Location = new Point(20, 35),
                Size = new Size(450, 45),
                TextAlign = ContentAlignment.MiddleCenter,
                Font = new Font("Segoe UI", 13, FontStyle.Bold),
                ForeColor = Color.Gold
            };

            lblHeard = new Label
            {
                Text = "Подготовка голосового движка...",
                Location = new Point(20, 90),
                Size = new Size(450, 80),
                TextAlign = ContentAlignment.MiddleCenter,
                Font = new Font("Segoe UI", 10, FontStyle.Italic),
                ForeColor = Color.Silver
            };

            lblSens = new Label
            {
                Text = "Чувствительность микрофона: 4%",
                Location = new Point(25, 200),
                AutoSize = true,
                Font = new Font("Segoe UI", 9),
                ForeColor = Color.Gray
            };

            trkSensitivity = new TrackBar
            {
                Location = new Point(220, 193),
                Width = 250,
                Minimum = 1,
                Maximum = 20,
                Value = 4,
                TickStyle = TickStyle.None
            };

            trkSensitivity.ValueChanged += (_, _) =>
            {
                voiceThreshold = trkSensitivity.Value / 100f;
                lblSens.Text = $"Чувствительность микрофона: {trkSensitivity.Value}%";
            };

            Controls.AddRange(new Control[] { lblStatus, lblHeard, lblSens, trkSensitivity });
        }

        private async Task InitLocalWhisperAndAudioAsync()
        {
            try
            {
                synth.SetOutputToDefaultAudioDevice();
                synth.Rate = 1;

                foreach (var installedVoice in synth.GetInstalledVoices())
                {
                    if (installedVoice.VoiceInfo.Culture.Name.StartsWith("ru", StringComparison.OrdinalIgnoreCase))
                    {
                        synth.SelectVoice(installedVoice.VoiceInfo.Name);
                        break;
                    }
                }

                if (!File.Exists(modelPath))
                {
                    lblStatus.Text = "⬇️ Первый запуск: качаю голос (142 МБ)...";
                    lblHeard.Text = "Подождите 10–20 секунд, это делается только один раз";

                    string tempPath = modelPath + ".tmp";
                    using (var modelStream = await WhisperGgmlDownloader.Default.GetGgmlModelAsync(GgmlType.Base))
                    await using (var fileWriter = File.Create(tempPath))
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

                waveIn = new WaveInEvent
                {
                    WaveFormat = new WaveFormat(16000, 1),
                    BufferMilliseconds = 100
                };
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
            if (isDisposing) return;

            float maxVolume = 0;
            for (int i = 0; i + 1 < e.BytesRecorded; i += 2)
            {
                short sample = (short)((e.Buffer[i + 1] << 8) | e.Buffer[i]);
                float volume = Math.Abs(sample / 32768f);
                if (volume > maxVolume) maxVolume = volume;
            }

            lock (audioLock)
            {
                if (isBusy || isSpeaking || whisperProcessor == null) return;

                if (!isRecording)
                {
                    if (maxVolume > voiceThreshold)
                        BeginInvoke(new Action(StartRecording));
                    return;
                }

                try
                {
                    waveWriter?.Write(e.Buffer, 0, e.BytesRecorded);
                    if (maxVolume > voiceThreshold * 0.7f)
                        lastVoiceTime = DateTime.Now;

                    if (!isStopping && (DateTime.Now - lastVoiceTime).TotalSeconds > 1.2)
                    {
                        isStopping = true;
                        BeginInvoke(new Action(() => _ = StopAndProcessLocalAsync()));
                    }
                }
                catch (Exception ex)
                {
                    BeginInvoke(new Action(() => lblHeard.Text = "Ошибка записи: " + ex.Message));
                }
            }
        }

        private void StartRecording()
        {
            lock (audioLock)
            {
                if (isRecording || isBusy || isStopping) return;

                isRecording = true;
                startVoiceTime = DateTime.Now;
                lastVoiceTime = DateTime.Now;
                audioStream = new MemoryStream();
                waveWriter = new WaveFileWriter(audioStream, new WaveFormat(16000, 1));
            }

            lblStatus.Text = "👂 Слушаю вас...";
            lblStatus.ForeColor = Color.Crimson;
        }

        private async Task StopAndProcessLocalAsync()
        {
            byte[] wavBytes;

            lock (audioLock)
            {
                if (!isRecording || waveWriter == null || audioStream == null || whisperProcessor == null)
                {
                    isStopping = false;
                    return;
                }

                isRecording = false;
                isBusy = true;

                try
                {
                    waveWriter.Flush();
                    wavBytes = audioStream.ToArray();
                }
                finally
                {
                    waveWriter.Dispose();
                    waveWriter = null;
                    audioStream.Dispose();
                    audioStream = null;
                }

                isStopping = false;
            }

            if ((DateTime.Now - startVoiceTime).TotalSeconds < 0.7)
            {
                isBusy = false;
                lblStatus.Text = "🎙️ Свободные руки: скажите «Система...»";
                lblStatus.ForeColor = Color.MediumSpringGreen;
                return;
            }

            lblStatus.Text = "🎧 Распознаю локально...";
            lblStatus.ForeColor = Color.Gold;

            try
            {
                using var stream = new MemoryStream(wavBytes);
                var textBuilder = new StringBuilder();

                await foreach (var result in whisperProcessor!.ProcessAsync(stream))
                    textBuilder.Append(result.Text);

                string text = textBuilder.ToString().Trim();
                if (string.IsNullOrWhiteSpace(text) || text.Length < 3) return;

                lblHeard.Text = $"Услышано: «{text}»";

                if (Regex.IsMatch(text, @"систем", RegexOptions.IgnoreCase))
                {
                    string cleanCommand = Regex.Replace(text, @"^.*?\bсистем[ауеы]?\b[\s,]*", "", RegexOptions.IgnoreCase).Trim();
                    if (string.IsNullOrEmpty(cleanCommand))
                        Speak("Слушаю вас.");
                    else
                        await RunCommandAsync(cleanCommand);
                }
            }
            catch (Exception ex)
            {
                lblHeed = lblHeard;
                lblHeard.Text = "Ошибка распознавания: " + ex.Message;
            }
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
            lblStatus.ForeColor = Color.Gold;

            string reply = await AskAIAsync(cmd);
            string speech = Regex.Replace(reply, @"\[[A-Z]+:[^\]]+\]", "").Trim();

            lblHeard.Text = $"Вы: «{cmd}»\nСистема: {speech}";
            if (!string.IsNullOrWhiteSpace(speech)) Speak(speech);

            foreach (Match match in Regex.Matches(reply, @"\[([A-Z]+):([^\]]+)\]"))
                await ExecActionAsync(match.Groups[1].Value, match.Groups[2].Value.Trim());
        }

        private async Task ExecActionAsync(string act, string parameter)
        {
            try
            {
                switch (act)
                {
                    case "YT":
                        string searchUrl = "https://www.youtube.com/results?search_query=" + Uri.EscapeDataString(parameter);
                        Process.Start(new ProcessStartInfo(searchUrl) { UseShellExecute = true });
                        break;

                    case "MEM":
                        await File.AppendAllTextAsync(memFile, $"- {parameter}{Environment.NewLine}");
                        break;

                    case "URL":
                        if (Uri.TryCreate(parameter, UriKind.Absolute, out Uri? uri)
                            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
                        {
                            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
                        }
                        break;

                    case "APP":
                        var app = apps.FirstOrDefault(x => x.Key.Contains(parameter, StringComparison.OrdinalIgnoreCase));
                        string executable = string.IsNullOrEmpty(app.Value) ? parameter : app.Value;
                        Process.Start(new ProcessStartInfo(executable) { UseShellExecute = true });
                        break;

                    case "SYS":
                        ExecuteSystemAction(parameter);
                        break;
                }
            }
            catch (Exception ex)
            {
                Speak("Не удалось выполнить: " + ex.Message);
            }
        }

        private void ExecuteSystemAction(string action)
        {
            switch (action)
            {
                case "VOL_UP":
                    TapKey(0xAF);
                    break;
                case "VOL_DOWN":
                    TapKey(0xAE);
                    break;
                case "MUTE":
                    TapKey(0xAD);
                    break;
                case "SCREENSHOT":
                    keybd_event(0x5B, 0, 0, UIntPtr.Zero);
                    keybd_event(0x10, 0, 0, UIntPtr.Zero);
                    keybd_event(0x53, 0, 0, UIntPtr.Zero);
                    keybd_event(0x53, 0, 2, UIntPtr.Zero);
                    keybd_event(0x10, 0, 2, UIntPtr.Zero);
                    keybd_event(0x5B, 0, 2, UIntPtr.Zero);
                    break;
            }
        }

        private static void TapKey(byte virtualKey)
        {
            keybd_event(virtualKey, 0, 0, UIntPtr.Zero);
            keybd_event(virtualKey, 0, 2, UIntPtr.Zero);
        }

        private void Speak(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;

            isSpeaking = true;
            synth.SpeakAsyncCancelAll();
            synth.SpeakAsync(text);
        }

        private async Task<string> AskAIAsync(string prompt)
        {
            try
            {
                string savedMemory = File.Exists(memFile)
                    ? await File.ReadAllTextAsync(memFile)
                    : "Пока пусто.";

                string systemPrompt = "Ты голосовой ИИ-помощник Windows по имени Система. Отвечай кратко (1-2 фразы) для озвучки.\n" +
                    $"ПАМЯТЬ:\n{savedMemory}\n\n" +
                    "Команды (пиши в конце): [YT:видео], [MEM:факт], [URL:https://...], " +
                    $"[APP:имя] (доступно: {string.Join(", ", apps.Keys.Take(60))}), [SYS:VOL_UP], " +
                    "[SYS:VOL_DOWN], [SYS:MUTE], [SYS:SCREENSHOT].";

                chatHistory.Add(new { role = "user", content = prompt });
                while (chatHistory.Count > 10)
                    chatHistory.RemoveAt(0);

                var messages = new List<object>
                {
                    new { role = "system", content = systemPrompt }
                };
                messages.AddRange(chatHistory);

                var body = new { messages };
                using var content = new StringContent(
                    JsonSerializer.Serialize(body),
                    Encoding.UTF8,
                    "application/json");

                string workerHost = "royal-field-333b.sabatserafim2016.workers.dev";
                using var response = await client.PostAsync("https://" + workerHost + "/chat", content);
                string rawJson = await response.Content.ReadAsStringAsync();

                if (!rawJson.TrimStart().StartsWith("{"))
                    return $"Ошибка сервера ({(int)response.StatusCode}): {rawJson[..Math.Min(90, rawJson.Length)]}";

                using var document = JsonDocument.Parse(rawJson);
                JsonElement root = document.RootElement;

                if (root.TryGetProperty("error", out JsonElement error))
                    return "Ошибка ИИ: " + (error.ValueKind == JsonValueKind.String ? error.GetString() : error.ToString());

                if (!root.TryGetProperty("choices", out JsonElement choices)
                    || choices.ValueKind != JsonValueKind.Array
                    || choices.GetArrayLength() == 0)
                {
                    return "ИИ вернул ответ в неизвестном формате.";
                }

                JsonElement message = choices[0].GetProperty("message");
                string answer = message.TryGetProperty("content", out JsonElement answerElement)
                    ? answerElement.GetString() ?? ""
                    : "";

                chatHistory.Add(new { role = "assistant", content = answer });
                return answer;
            }
            catch (Exception ex)
            {
                return "Не удалось связаться с ИИ: " + ex.Message;
            }
        }

        private void CleanupAudio()
        {
            isDisposing = true;

            lock (audioLock)
            {
                waveIn?.StopRecording();
                waveIn?.Dispose();
                waveIn = null;

                waveWriter?.Dispose();
                waveWriter = null;

                audioStream?.Dispose();
                audioStream = null;
            }

            try
            {
                synth.SpeakAsyncCancelAll();
                synth.Dispose();
            }
            catch
            {
                // Best-effort cleanup on form close.
            }
        }
    }
}
