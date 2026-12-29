# BOMJCODEC Studio

Windows desktop recorder built with .NET 8 / WPF.

## Build

```powershell
dotnet publish ./BOMJCODEC.Studio.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o ./publish
```

The GitHub Actions workflow downloads a Windows FFmpeg build and places `ffmpeg.exe` next to `BOMJCODEC.Studio.exe` in the published artifact. Keep both files in the same folder when running the application.

## Recording

- Desktop video is captured with FFmpeg `gdigrab`.
- System audio is captured through WASAPI loopback.
- Microphone audio is captured through WASAPI capture.
- The two audio sources are mixed to 48 kHz, 16-bit, stereo PCM and passed to FFmpeg through standard input.

If Windows reports no microphone signal, verify the selected input device and Windows microphone privacy permissions. For system audio, select the active playback device that is currently producing sound.

## Исправления предпросмотра и воспроизведения

- Живой предпросмотр обновляется примерно 4 раза в секунду и показывает сообщение с причиной, если Windows запрещает захват экрана.
- Записи сохраняются в MP4 (H.264/AAC) с `faststart` для более быстрого открытия.
- После завершения записи кнопка «Открыть видео» запускает сохранённый файл в стандартном видеоплеере Windows. Если последней записи нет, можно выбрать любой существующий видеофайл.
- Для корректного завершения MP4 нажимайте «Остановить» и дождитесь сообщения о сохранении файла.
