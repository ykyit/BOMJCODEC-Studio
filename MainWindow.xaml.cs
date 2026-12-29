using NAudio.CoreAudioApi;
using NAudio.Wave;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Threading;
using Microsoft.Win32;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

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
    private DispatcherTimer? _previewTimer;
    private string? _ffmpegLogPath;
    private readonly object _logLock = new();
    private readonly Queue<string> _recentFfmpegLines = new();
    private bool _isStopping;

    public MainWindow()
    {
        InitializeComponent();
        OutputFolderBox.Text = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "BOMJCODEC");
        RefreshAudioDevices();
        StartPreview();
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
            System.Windows.MessageBox.Show($"Не удалось получить список аудиоустройств:\n{ex.Message}",
                "Аудиоустройства", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
        }
    }

    private async void RecordButton_Click(object sender, RoutedEventArgs e)
    {
        if (_ffmpeg is { HasExited: false }) return;

        string ffmpegPath = Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe");
        if (!File.Exists(ffmpegPath))
        {
            System.Windows.MessageBox.Show("В комплекте не найден ffmpeg.exe. Скачай новую сборку из GitHub Actions — теперь FFmpeg включается автоматически.",
                "Не найден FFmpeg", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
            return;
        }

        bool useMic = MicCheck.IsChecked == true;
        bool useSystem = SystemAudioCheck.IsChecked == true;
        if (!useMic && !useSystem)
        {
            System.Windows.MessageBox.Show("Включи хотя бы один аудиоисточник или продолжи без звука.",
                "Аудио отключено", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);
        }
        if (useMic && MicDeviceBox.SelectedItem is not AudioDeviceItem)
        {
            System.Windows.MessageBox.Show("Выбери микрофон или отключи запись микрофона.", "Нет микрофона",
                System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
            return;
        }
        if (useSystem && OutputDeviceBox.SelectedItem is not AudioDeviceItem)
        {
            System.Windows.MessageBox.Show("Выбери устройство вывода звука или отключи системный звук.", "Нет устройства вывода",
                System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
            return;
        }

        string folder = string.IsNullOrWhiteSpace(OutputFolderBox.Text)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "BOMJCODEC")
            : Environment.ExpandEnvironmentVariables(OutputFolderBox.Text.Trim());
        Directory.CreateDirectory(folder);

        int bitrate = QualityBox.SelectedIndex switch { 0 => 12000, 2 => 35000, _ => 20000 };
        _currentOutput = Path.Combine(folder, $"BOMJCODEC_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.mp4");
        _ffmpegLogPath = Path.Combine(folder, $"BOMJCODEC_FFmpeg_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.log");
        lock (_logLock) _recentFfmpegLines.Clear();
        _isStopping = false;
        OpenVideoButton.IsEnabled = false;

        // Audio is mixed in-process from WASAPI capture streams and piped to FFmpeg as 48 kHz stereo PCM.
        // Keep input options immediately adjacent to their input. Some FFmpeg builds
        // reject thread_queue_size for gdigrab, which caused error -22 on startup.
        var args = $"-hide_banner -y -f gdigrab -framerate 30 -draw_mouse 1 -i desktop " +
                   $"-f s16le -ar 48000 -ac 2 -i pipe:0 " +
                   $"-map 0:v:0 -map 1:a:0 -c:v libx264 -preset veryfast -b:v {bitrate}k " +
                   $"-pix_fmt yuv420p -c:a aac -b:a 192k -af aresample=async=1:first_pts=0 " +
                   $"-movflags +faststart -max_muxing_queue_size 2048 \"{_currentOutput}\"";

        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = ffmpegPath, Arguments = args, UseShellExecute = false,
                CreateNoWindow = true, RedirectStandardInput = true,
                RedirectStandardError = true, RedirectStandardOutput = true
            };
            _ffmpeg = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
            _ffmpeg.Exited += (_, _) => Dispatcher.BeginInvoke(new Action(OnFfmpegExited));
            _ffmpeg.Start();
            _ = DrainErrorsAsync(_ffmpeg, _ffmpegLogPath);

            _micBuffer = new BufferedWaveProvider(MixFormat) { DiscardOnBufferOverflow = true, BufferDuration = TimeSpan.FromSeconds(2), ReadFully = true };
            _systemBuffer = new BufferedWaveProvider(MixFormat) { DiscardOnBufferOverflow = true, BufferDuration = TimeSpan.FromSeconds(2), ReadFully = true };

            if (useMic)
            {
                var item = (AudioDeviceItem)MicDeviceBox.SelectedItem;
                _micDevice?.Dispose();
                _micDevice = _deviceEnumerator.GetDevice(item.Id);
                _micCapture = new WasapiCapture(_micDevice);
                _micCapture.WaveFormat = MixFormat;
                _micCapture.DataAvailable += (_, ev) =>
                {
                    _micBuffer?.AddSamples(ev.Buffer, 0, ev.BytesRecorded);
                    UpdateAudioMeter(ev.Buffer, ev.BytesRecorded, MicLevel);
                };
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
                _loopbackCapture.DataAvailable += (_, ev) =>
                {
                    _systemBuffer?.AddSamples(ev.Buffer, 0, ev.BytesRecorded);
                    UpdateAudioMeter(ev.Buffer, ev.BytesRecorded, SystemLevel);
                };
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
            System.Windows.MessageBox.Show($"Не удалось начать запись:\n{ex.Message}", "Ошибка записи",
                System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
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

    private async Task DrainErrorsAsync(Process process, string? logPath)
    {
        try
        {
            await using var log = logPath == null ? Stream.Null : new FileStream(
                logPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
            await using var writer = new StreamWriter(log) { AutoFlush = true };
            string? line;
            while ((line = await process.StandardError.ReadLineAsync()) != null)
            {
                lock (_logLock)
                {
                    _recentFfmpegLines.Enqueue(line);
                    while (_recentFfmpegLines.Count > 30) _recentFfmpegLines.Dequeue();
                }
                await writer.WriteLineAsync(line);
            }
        }
        catch { }
    }

    private async void StopButton_Click(object sender, RoutedEventArgs e) => await StopRecordingAsync();

    private async Task StopRecordingAsync()
    {
        _isStopping = true;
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
        OpenVideoButton.IsEnabled = !string.IsNullOrWhiteSpace(_currentOutput) &&
                                    File.Exists(_currentOutput) && new FileInfo(_currentOutput).Length > 0;
        if (OpenVideoButton.IsEnabled)
            OutputStatus.Text = $"Видео сохранено: {_currentOutput}";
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
            Dispatcher.BeginInvoke(new Action(OnFfmpegExited));
            return;
        }
        if (_ffmpeg == null || _isStopping) return;
        int exitCode = -1;
        try { exitCode = _ffmpeg.ExitCode; } catch { }
        _ = HandleUnexpectedFfmpegExitAsync(exitCode);
    }

    private async Task HandleUnexpectedFfmpegExitAsync(int exitCode)
    {
        // If FFmpeg fails on startup, do not leave WASAPI devices running in the background.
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

        _ffmpeg?.Dispose();
        _ffmpeg = null;
        SetRecordingState(false);
        OpenVideoButton.IsEnabled = !string.IsNullOrWhiteSpace(_currentOutput) &&
                                    File.Exists(_currentOutput) && new FileInfo(_currentOutput).Length > 0;
        if (exitCode != 0)
        {
            string details;
            lock (_logLock) details = string.Join(Environment.NewLine, _recentFfmpegLines.TakeLast(12));
            OutputStatus.Text = $"FFmpeg завершился с кодом {exitCode}. Журнал: {_ffmpegLogPath}";
            System.Windows.MessageBox.Show(
                $"FFmpeg не смог продолжить запись (код {exitCode}).\n\nПоследние сообщения:\n{details}\n\nПолный журнал: {_ffmpegLogPath}",
                "Ошибка FFmpeg", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
        }
    }


    private void StartPreview()
    {
        // A moderate refresh rate avoids repeatedly allocating full-resolution frames
        // while still providing a smooth enough desktop preview.
        _previewTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _previewTimer.Tick += (_, _) => UpdatePreviewFrame();
        _previewTimer.Start();
    }

    private void UpdatePreviewFrame()
    {
        if (!IsLoaded || PreviewImage.ActualWidth < 2 || PreviewImage.ActualHeight < 2) return;

        try
        {
            var bounds = System.Windows.Forms.SystemInformation.VirtualScreen;
            if (bounds.Width <= 0 || bounds.Height <= 0)
            {
                ShowPreviewMessage("Не удалось определить размеры рабочего стола.");
                return;
            }

            // Scale before allocating the preview bitmap to keep memory use predictable.
            double scale = Math.Min(1.0, Math.Min(1280.0 / bounds.Width, 720.0 / bounds.Height));
            int width = Math.Max(1, (int)Math.Round(bounds.Width * scale));
            int height = Math.Max(1, (int)Math.Round(bounds.Height * scale));

            using var full = new System.Drawing.Bitmap(bounds.Width, bounds.Height,
                System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            using (var graphics = System.Drawing.Graphics.FromImage(full))
            {
                graphics.CopyFromScreen(bounds.Left, bounds.Top, 0, 0,
                    new System.Drawing.Size(bounds.Width, bounds.Height),
                    System.Drawing.CopyPixelOperation.SourceCopy);
            }

            using var preview = new System.Drawing.Bitmap(width, height,
                System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            using (var graphics = System.Drawing.Graphics.FromImage(preview))
            {
                graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBilinear;
                graphics.DrawImage(full, 0, 0, width, height);
            }

            IntPtr hBitmap = preview.GetHbitmap();
            try
            {
                var source = Imaging.CreateBitmapSourceFromHBitmap(
                    hBitmap, IntPtr.Zero, Int32Rect.Empty,
                    BitmapSizeOptions.FromWidthAndHeight(width, height));
                source.Freeze();
                PreviewImage.Source = source;
                PreviewMessage.Visibility = Visibility.Collapsed;
            }
            finally { DeleteObject(hBitmap); }
        }
        catch (Exception ex)
        {
            ShowPreviewMessage("Предпросмотр недоступен: " + ex.Message);
        }
    }

    private void ShowPreviewMessage(string message)
    {
        PreviewStatus.Text = message;
        PreviewMessage.Visibility = Visibility.Visible;
    }

    private void OpenVideoButton_Click(object sender, RoutedEventArgs e)
    {
        string? selected = null;
        if (!string.IsNullOrWhiteSpace(_currentOutput) && File.Exists(_currentOutput))
            selected = _currentOutput;
        else
        {
            var dialog = new OpenFileDialog
            {
                Title = "Открыть записанное видео",
                Filter = "Видеофайлы|*.mp4;*.mkv;*.mov;*.avi;*.wmv|Все файлы|*.*",
                CheckFileExists = true
            };
            if (dialog.ShowDialog(this) == true) selected = dialog.FileName;
        }

        if (selected == null) return;
        try
        {
            Process.Start(new ProcessStartInfo { FileName = selected, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($"Не удалось открыть видео:\n{ex.Message}",
                "Воспроизведение", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void UpdateAudioMeter(byte[] buffer, int bytesRecorded, System.Windows.Controls.ProgressBar meter)
    {
        if (bytesRecorded < 2) return;

        // WASAPI can expose PCM or IEEE-float buffers depending on the device.
        // Decode according to the actual stream format instead of assuming 16-bit PCM.
        WaveFormat? format = meter == MicLevel ? _micCapture?.WaveFormat : _loopbackCapture?.WaveFormat;
        int bits = format?.BitsPerSample ?? 16;
        bool isFloat = format?.Encoding == WaveFormatEncoding.IeeeFloat;
        int sampleBytes = Math.Max(1, bits / 8);
        int sampleCount = bytesRecorded / sampleBytes;
        if (sampleCount <= 0) return;

        double sum = 0;
        int valid = 0;
        for (int i = 0; i + sampleBytes <= bytesRecorded; i += sampleBytes)
        {
            double sample;
            if (isFloat && sampleBytes == 4)
                sample = BitConverter.ToSingle(buffer, i);
            else if (bits == 16)
                sample = BitConverter.ToInt16(buffer, i) / 32768.0;
            else if (bits == 24)
            {
                int value = buffer[i] | (buffer[i + 1] << 8) | (buffer[i + 2] << 16);
                if ((value & 0x800000) != 0) value |= unchecked((int)0xFF000000);
                sample = value / 8388608.0;
            }
            else if (bits == 32)
                sample = BitConverter.ToInt32(buffer, i) / 2147483648.0;
            else if (bits == 8)
                sample = (buffer[i] - 128) / 128.0;
            else
                continue;

            if (double.IsFinite(sample))
            {
                sum += sample * sample;
                valid++;
            }
        }

        double rms = Math.Sqrt(sum / Math.Max(1, valid));
        double level = Math.Clamp(rms * 250.0, 0, 100);
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (meter == MicLevel)
            {
                MicLevel.Value = level;
                MicAudioState.Text = level > 1 ? $"Сигнал: {level:0}%" : "Сигнал не обнаружен";
            }
            else
            {
                SystemLevel.Value = level;
                SystemAudioState.Text = level > 1 ? $"Сигнал: {level:0}%" : "Нет системного звука";
            }
        }));
    }

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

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
        StatusText.Foreground = recording ? System.Windows.Media.Brushes.IndianRed : (System.Windows.Media.Brush)FindResource("MutedBrush");
        StatusDot.Fill = recording ? System.Windows.Media.Brushes.IndianRed : System.Windows.Media.Brushes.Gray;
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
        _previewTimer?.Stop();
        await StopRecordingAsync();
        _deviceEnumerator.Dispose();
        base.OnClosed(e);
    }

    private sealed record AudioDeviceItem(string Id, string Name);
}
