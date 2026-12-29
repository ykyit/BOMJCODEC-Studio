using Microsoft.Win32;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;

namespace BOMJCODEC.Studio;

public partial class MainWindow : Window
{
    private Process? _ffmpeg;
    private string? _currentOutput;

    public MainWindow()
    {
        InitializeComponent();
        OutputFolderBox.Text = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
            "BOMJCODEC");
    }

    private async void RecordButton_Click(object sender, RoutedEventArgs e)
    {
        if (_ffmpeg is not null && !_ffmpeg.HasExited)
            return;

        string ffmpeg = Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe");
        if (!File.Exists(ffmpeg))
        {
            MessageBox.Show(
                "Не найден ffmpeg.exe.\n\nПоложи ffmpeg.exe рядом с BOMJCODEC.Studio.exe. " +
                "Инструкция находится в README проекта.",
                "Не найден FFmpeg", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        string folder = OutputFolderBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(folder))
            folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "BOMJCODEC");

        Directory.CreateDirectory(folder);
        int bitrate = QualityBox.SelectedIndex switch
        {
            0 => 12000,
            2 => 35000,
            _ => 20000
        };
        _currentOutput = Path.Combine(folder, $"BOMJCODEC_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.mkv");

        // Windows desktop capture via FFmpeg gdigrab. Audio is added in a later milestone.
        var startInfo = new ProcessStartInfo
        {
            FileName = ffmpeg,
            Arguments = $"-hide_banner -y -f gdigrab -framerate 60 -i desktop -c:v libx264 -preset veryfast -b:v {bitrate}k -pix_fmt yuv420p \"{_currentOutput}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true
        };

        try
        {
            _ffmpeg = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
            _ffmpeg.Exited += (_, _) => Dispatcher.Invoke(() => SetRecordingState(false));
            _ffmpeg.Start();
            _ = _ffmpeg.StandardError.ReadToEndAsync();

            SetRecordingState(true);
            OutputStatus.Text = $"Запись: {Path.GetFileName(_currentOutput)}";
        }
        catch (Exception ex)
        {
            _ffmpeg = null;
            MessageBox.Show($"Не удалось запустить запись:\n{ex.Message}", "Ошибка", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void StopButton_Click(object sender, RoutedEventArgs e)
    {
        if (_ffmpeg is null || _ffmpeg.HasExited)
            return;

        try
        {
            // q asks FFmpeg to finalize the container cleanly.
            _ffmpeg.StandardInput.WriteLine("q");
        }
        catch
        {
            try { _ffmpeg.Kill(entireProcessTree: true); } catch { }
        }
    }

    private void BrowseButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Папка для записей BOMJCODEC" };
        if (dialog.ShowDialog() == true)
            OutputFolderBox.Text = dialog.FolderName;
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
            OutputStatus.Text = _currentOutput is not null && File.Exists(_currentOutput)
                ? $"Файл сохранён: {_currentOutput}"
                : "Готов к записи";
            _ffmpeg = null;
        }
    }
}
