using NAudio.CoreAudioApi;
using NAudio.Wave;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Threading;
using Microsoft.Win32;

namespace BOMJCODEC.Studio;

public partial class MainWindow : Window
{
    private static readonly WaveFormat MixFormat = new(48000, 16, 2);
    private Process? _ffmpeg;
    private WasapiCapture? _micCapture;
    private WasapiLoopbackCapture? _loopbackCapture;
    private MMDevice? _micDevice;
    private MMDevice? _renderDevice;
    private BufferedWaveProvider? _micBuffer;
    private BufferedWaveProvider? _systemBuffer;
    private CancellationTokenSource? _audioPumpCts;
    private Task? _audioPumpTask;
    private string? _currentOutput;
    private readonly MMDeviceEnumerator _deviceEnumerator = new();

    public MainWindow()
    {
        InitializeComponent();
        OutputFolderBox.Text = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "BOMJCODEC");
        RefreshAudioDevices();
    }

    private void RefreshDevicesButton_Click(object sender, RoutedEventArgs e) => RefreshAudioDevices();

    private void RefreshAudioDevices()
    {
        try
        {
            var oldMicId = (MicDeviceBox.SelectedItem as AudioDeviceItem)?.Id;
            var oldOutputId = (OutputDeviceBox.SelectedItem as AudioDeviceItem)?.Id;
            var mics = _deviceEnumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active)
                .Select(d => new AudioDeviceItem(d.ID, d.FriendlyName)).ToList();
            var outputs = _deviceEnumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active)
                .Select(d => new AudioDeviceItem(d.ID, d.FriendlyName)).ToList();

            MicDeviceBox.ItemsSource = mics;
            OutputDeviceBox.ItemsSource = outputs;
            MicDeviceBox.SelectedItem = mics.FirstOrDefault(d => d.Id == oldMicId) ?? mics.FirstOrDefault();
            OutputDeviceBox.SelectedItem = outputs.FirstOrDefault(d => d.Id == oldOutputId) ?? outputs.FirstOrDefault();
            MicAudioState.Text = mics.Count == 0 ? "Микрофоны не найдены" : $"{mics.Count} устройств";
            SystemAudioState.Text = outputs.Count == 0 ? "Выходы не найдены" : $"{outputs.Count} устройств";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Не удалось получить список аудиоустройств:\n{ex.Message}",
                "Аудиоустройства", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void RecordButton_Click(object sender, RoutedEventArgs e)
    {
        if (_ffmpeg is { HasExited: false }) return;

        string ffmpegPath = Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe");
        if (!File.Exists(ffmpegPath))
        {
            MessageBox.Show("В комплекте не найден ffmpeg.exe. Скачай новую сборку из GitHub Actions — теперь FFmpeg включается автоматически.",
                "Не найден FFmpeg", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        bool useMic = MicCheck.IsChecked == true;
        bool useSystem = SystemAudioCheck.IsChecked == true;
        if (!useMic && !useSystem)
        {
            MessageBox.Show("Включи хотя бы один аудиоисточник или продолжи без звука.",
                "Аудио отключено", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        if (useMic && MicDeviceBox.SelectedItem is not AudioDeviceItem)
        {
            MessageBox.Show("Выбери микрофон или отключи запись микрофона.", "Нет микрофона",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (useSystem && OutputDeviceBox.SelectedItem is not AudioDeviceItem)
        {
            MessageBox.Show("Выбери устройство вывода звука или отключи системный звук.", "Нет устройства вывода",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        string folder = string.IsNullOrWhiteSpace(OutputFolderBox.Text)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "BOMJCODEC")
            : Environment.ExpandEnvironmentVariables(OutputFolderBox.Text.Trim());
        Directory.CreateDirectory(folder);

        int bitrate = QualityBox.SelectedIndex switch { 0 => 12000, 2 => 35000, _ => 20000 };
        _currentOutput = Path.Combine(folder, $"BOMJCODEC_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.mkv");

        // Audio is mixed in-process from WASAPI capture streams and piped to FFmpeg as 48 kHz stereo PCM.
        var args = $"-hide_banner -y -thread_queue_size 1024 -f gdigrab -framerate 60 -draw_mouse 1 -i desktop " +
                   $"-thread_queue_size 1024 -f s16le -ar 48000 -ac 2 -i pipe:0 " +
                   $"-map 0:v:0 -map 1:a:0 -c:v libx264 -preset veryfast -b:v {bitrate}k " +
                   $"-pix_fmt yuv420p -c:a aac -b:a 192k -af aresample=async=1:first_pts=0 " +
                   $"-max_muxing_queue_size 2048 \"{_currentOutput}\"";

        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = ffmpegPath, Arguments = args, UseShellExecute = false,
                CreateNoWindow = true, RedirectStandardInput = true,
                RedirectStandardError = true, RedirectStandardOutput = true
            };
            _ffmpeg = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
            _ffmpeg.Exited += (_, _) => Dispatcher.Invoke(() => OnFfmpegExited());
            _ffmpeg.Start();
            _ = DrainErrorsAsync(_ffmpeg);

            _micBuffer = new BufferedWaveProvider(MixFormat) { DiscardOnBufferOverflow = true, BufferDuration = TimeSpan.FromSeconds(2), ReadFully = true };
            _systemBuffer = new BufferedWaveProvider(MixFormat) { DiscardOnBufferOverflow = true, BufferDuration = TimeSpan.FromSeconds(2), ReadFully = true };

            if (useMic)
            {
                var item = (AudioDeviceItem)MicDeviceBox.SelectedItem;
                _micDevice?.Dispose();
                _micDevice = _deviceEnumerator.GetDevice(item.Id);
                _micCapture = new WasapiCapture(_micDevice);
                _micCapture.WaveFormat = MixFormat;
                _micCapture.DataAvailable += (_, ev) => _micBuffer?.AddSamples(ev.Buffer, 0, ev.BytesRecorded);
                _micCapture.RecordingStopped += (_, ev) =>
                {
                    if (ev.Exception != null) Dispatcher.Invoke(() => OutputStatus.Text = "Ошибка микрофона: " + ev.Exception.Message);
                };
                _micCapture.StartRecording();
            }

            if (useSystem)
            {
                var item = (AudioDeviceItem)OutputDeviceBox.SelectedItem;
                _renderDevice?.Dispose();
                _renderDevice = _deviceEnumerator.GetDevice(item.Id);
                _loopbackCapture = new WasapiLoopbackCapture(_renderDevice);
                _loopbackCapture.WaveFormat = MixFormat;
                _loopbackCapture.DataAvailable += (_, ev) => _systemBuffer?.AddSamples(ev.Buffer, 0, ev.BytesRecorded);
                _loopbackCapture.RecordingStopped += (_, ev) =>
                {
                    if (ev.Exception != null) Dispatcher.Invoke(() => OutputStatus.Text = "Ошибка системного звука: " + ev.Exception.Message);
                };
                _loopbackCapture.StartRecording();
            }

            _audioPumpCts = new CancellationTokenSource();
            _audioPumpTask = PumpMixedAudioAsync(_ffmpeg, useMic, useSystem, _audioPumpCts.Token);
            SetRecordingState(true);
            OutputStatus.Text = $"Запись экрана и звука: {Path.GetFileName(_currentOutput)}";
        }
        catch (Exception ex)
        {
            await StopCaptureAsync();
            try { if (_ffmpeg is { HasExited: false }) _ffmpeg.Kill(true); } catch { }
            _ffmpeg?.Dispose();
            _ffmpeg = null;
            MessageBox.Show($"Не удалось начать запись:\n{ex.Message}", "Ошибка записи",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async Task PumpMixedAudioAsync(Process process, bool useMic, bool useSystem, CancellationToken token)
    {
        byte[] mic = new byte[1920];
        byte[] sys = new byte[1920];
        byte[] mixed = new byte[1920];
        try
        {
            while (!token.IsCancellationRequested && !process.HasExited)
            {
                Array.Clear(mic);
                Array.Clear(sys);
                if (useMic) _micBuffer?.Read(mic, 0, mic.Length);
                if (useSystem) _systemBuffer?.Read(sys, 0, sys.Length);

                for (int i = 0; i < mixed.Length; i += 2)
                {
                    short a = BitConverter.ToInt16(mic, i);
                    short b = BitConverter.ToInt16(sys, i);
                    int sum = a + b;
                    short sample = (short)Math.Clamp(sum, short.MinValue, short.MaxValue);
                    mixed[i] = (byte)(sample & 0xff);
                    mixed[i + 1] = (byte)((sample >> 8) & 0xff);
                }

                await process.StandardInput.BaseStream.WriteAsync(mixed.AsMemory(0, mixed.Length), token);
                await process.StandardInput.BaseStream.FlushAsync(token);
                await Task.Delay(10, token);
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (Exception ex)
        {
            Dispatcher.Invoke(() => OutputStatus.Text = "Проблема аудиопотока: " + ex.Message);
        }
    }

    private static async Task DrainErrorsAsync(Process process)
    {
        try
        {
            string? line;
            while ((line = await process.StandardError.ReadLineAsync()) != null)
            {
                // Keep the pipe drained so FFmpeg cannot block on a full stderr buffer.
            }
        }
        catch { }
    }

    private async void StopButton_Click(object sender, RoutedEventArgs e) => await StopRecordingAsync();

    private async Task StopRecordingAsync()
    {
        StopButton.IsEnabled = false;
        await StopCaptureAsync();
        if (_audioPumpCts != null)
        {
            await _audioPumpCts.CancelAsync();
            if (_audioPumpTask != null)
            {
                try { await _audioPumpTask; } catch { }
            }
            _audioPumpCts.Dispose();
            _audioPumpCts = null;
        }

        if (_ffmpeg is { HasExited: false })
        {
            try
            {
                await _ffmpeg.StandardInput.BaseStream.FlushAsync();
                _ffmpeg.StandardInput.Close();
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
                await _ffmpeg.WaitForExitAsync(timeout.Token);
            }
            catch
            {
                try { _ffmpeg.Kill(true); } catch { }
            }
        }
        _ffmpeg?.Dispose();
        _ffmpeg = null;
        SetRecordingState(false);
    }

    private async Task StopCaptureAsync()
    {
        try { _micCapture?.StopRecording(); } catch { }
        try { _loopbackCapture?.StopRecording(); } catch { }
        _micCapture?.Dispose(); _micCapture = null;
        _loopbackCapture?.Dispose(); _loopbackCapture = null;
        _micDevice?.Dispose(); _micDevice = null;
        _renderDevice?.Dispose(); _renderDevice = null;
        await Task.CompletedTask;
    }

    private void OnFfmpegExited()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(OnFfmpegExited);
            return;
        }
        if (_ffmpeg == null) return;
        SetRecordingState(false);
    }

    private void BrowseButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Папка для записей BOMJCODEC" };
        if (dialog.ShowDialog() == true) OutputFolderBox.Text = dialog.FolderName;
    }

    private void SetRecordingState(bool recording)
    {
        RecordButton.IsEnabled = !recording;
        StopButton.IsEnabled = recording;
        StatusText.Text = recording ? "ИДЁТ ЗАПИСЬ" : "ОЖИДАНИЕ";
        StatusText.Foreground = recording ? Brushes.IndianRed : (Brush)FindResource("MutedBrush");
        StatusDot.Fill = recording ? Brushes.IndianRed : Brushes.Gray;
        if (!recording)
        {
            MicLevel.Value = 0;
            SystemLevel.Value = 0;
            if (_currentOutput != null && File.Exists(_currentOutput))
                OutputStatus.Text = $"Файл сохранён: {_currentOutput}";
            else if (OutputStatus.Text.StartsWith("Запись"))
                OutputStatus.Text = "Запись остановлена";
        }
        else
        {
            MicAudioState.Text = MicCheck.IsChecked == true ? "Захват включён" : "Отключён";
            SystemAudioState.Text = SystemAudioCheck.IsChecked == true ? "Loopback включён" : "Отключён";
        }
    }

    protected override async void OnClosed(EventArgs e)
    {
        await StopRecordingAsync();
        _deviceEnumerator.Dispose();
        base.OnClosed(e);
    }

    private sealed record AudioDeviceItem(string Id, string Name);
}
