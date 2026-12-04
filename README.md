# QuickLook.Plugin.MsczViewer v6

MuseScore `.mscz` preview plugin for QuickLook.

## v6 changes

- Uses QuickLook's classic `QuickLook.Plugin.PDFViewer.PdfViewerControl` directly.
- MuseScore renders the complete score to PDF in the background.
- The embedded MSCZ thumbnail remains the instant fallback while the PDF is rendered.
- Once the PDF is ready, it replaces the thumbnail and provides QuickLook's normal multi-page PDF experience.
- Playback controls remain in a footer below the score and do not cover the score while audio is rendering.
- Audio is rendered to WAV on demand and played with WPF `MediaPlayer`.

## Build

This version expects the classic PDF viewer plugin to be installed at:

`%LOCALAPPDATA%\Programs\QuickLook\QuickLook.Plugin\QuickLook.Plugin.PDFViewer\QuickLook.Plugin.PDFViewer.dll`

This is the PDF plugin you confirmed is installed. The project references that DLL directly at build time but does **not** copy or package it; QuickLook already supplies it at runtime.

Build from PowerShell:

```powershell
dotnet build -c Release
```

Then package/install the Release output as with the previous version.

If MSBuild reports that `QuickLook.Plugin.PDFViewer.dll` cannot be found, verify the path above or adjust the `HintPath` in the `.csproj`.

Before testing, clear the cache:

```powershell
Remove-Item "$env:TEMP\QuickLook.MsczViewer" -Recurse -Force
```
