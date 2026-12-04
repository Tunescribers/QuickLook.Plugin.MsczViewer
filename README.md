# QuickLook.Plugin.MsczViewer

A MuseScore file preview plugin for [QuickLook for Windows](https://github.com/QL-Win/QuickLook).

Preview `.mscz` files directly in Windows Explorer by selecting a file and pressing **Space**.

## Features

- **Instant preview:** displays the thumbnail embedded in the MuseScore file.
- **Full-score rendering:** automatically renders the complete score to PDF in the background, using MuseScore.
- **Multi-page viewing:** uses QuickLook's existing PDF viewer for page navigation, zooming and scrolling.
- **Audio playback:** renders the score to WAV on demand, with playback, pause, stop and seek controls.
- **Background caching:** keeps rendered PDFs and audio files for faster subsequent previews.
- **Automatic cache management:** removes old cached files and limits the total cache size.

The embedded thumbnail is displayed immediately, without waiting for MuseScore to render the score. If MuseScore is unavailable or a rendering operation fails, the plugin retains the thumbnail preview.

## Requirements

- Windows
- [QuickLook](https://github.com/QL-Win/QuickLook)
- QuickLook's classic **PDF Viewer** plugin
- [MuseScore 3 or MuseScore 4](https://musescore.org/) for full PDF rendering and audio playback

**Note:** MuseScore is optional. Without it, the plugin can still display the thumbnail embedded in the `.mscz` file. The QuickLook PDF Viewer plugin is required because this plugin uses its PDF viewer control to display the rendered score.

## Installation

1. Download the latest `QuickLook.Plugin.MsczViewer.qlplugin` file from the [Releases page](https://github.com/Tunescribers/QuickLook.Plugin.MsczViewer/releases/latest).
2. Make sure QuickLook is running.
3. In Windows Explorer, select the downloaded `.qlplugin` file and press **Space**.
4. Click **Install** when prompted.
5. Restart QuickLook.

You can then select any `.mscz` file in Windows Explorer and press **Space** to preview it.

## Building from source

### Prerequisites

To build the plugin, you will need:

- Windows
- Visual Studio 2022 with the .NET desktop development workload, or a compatible .NET SDK
- The .NET Framework 4.6.2 Developer Pack / Targeting Pack
- QuickLook installed, including its classic PDF Viewer plugin
- Git (if cloning the repository)

The project targets **.NET Framework 4.6.2**, matching QuickLook's plugin framework.

### Dependencies

The project uses:

- `QuickLook.Common` (NuGet): provides the QuickLook plugin interface.
- `QuickLook.Plugin.PDFViewer.dll`: provides the PDF viewer control used to display rendered scores. This is referenced from an existing QuickLook installation rather than included as a separate NuGet dependency.
- .NET Framework/WPF and the standard compression libraries.

The PDF Viewer DLL is referenced at build time but is not copied into the plugin output. QuickLook provides this assembly when the plugin runs.

### Build steps

1. Clone or download this repository.
2. Open a PowerShell terminal in the project directory.
3. Check that the PDF Viewer DLL is available at the path expected by the project file:

   ```text
   %LOCALAPPDATA%\Programs\QuickLook\QuickLook.Plugin\QuickLook.Plugin.PDFViewer\QuickLook.Plugin.PDFViewer.dll
   ```

4. Restore the NuGet dependencies and build the project:

   ```powershell
   dotnet restore
   dotnet build -c Release
   ```

5. The compiled output is placed in `bin\Release`.

If the PDF Viewer DLL is installed somewhere else, supply its location when building. See the project file for the `PdfViewerDllPath` property.

If the build reports that .NET Framework reference assemblies are missing, install the .NET Framework 4.6.2 Developer Pack / Targeting Pack. Having the .NET Framework runtime installed is not necessarily sufficient to build a project targeting that framework.

### Runtime behaviour

MuseScore is discovered automatically from standard installation locations, the Windows application registry, or the system `PATH`.

The plugin looks for MuseScore 4 and MuseScore 3. If MuseScore cannot be found, the embedded thumbnail remains available, but PDF rendering and audio playback will not be available.

### Cache

Rendered files are stored under:

```text
%TEMP%\QuickLook.MsczViewer
```

The cache is managed automatically when the plugin initialises. Files older than seven days are removed, and the cache is limited to approximately 500 MB.

To clear the cache manually, close QuickLook and run:

```powershell
Remove-Item "$env:TEMP\QuickLook.MsczViewer" -Recurse -Force
```

## Contributing

Bug reports, suggestions and contributions are welcome. Please open an issue before undertaking substantial changes.

## Licence

This project is licensed under the GNU General Public License v3.0. See [LICENSE](LICENSE) for details.
