# Synode SOLIDWORKS add-in

SOLIDWORKS COM add-in (`PluginSynode.dll`, .NET Framework 4.8) that exports the active
part or assembly (component hierarchy, transforms, solid bodies and DSPBR appearances)
to a binary glTF 2.0 file (`.glb`) using SharpGLTF. The same add-in signs in to Synode
and uploads the active model to the Asset Library.

## Project layout

```text
solidworks-export-plugin/
├── SwAddin.cs                      COM add-in entry point (ISwAddin) and registration
├── Commands/ExportGlbCommand.cs    "Export to GLB" command
├── Export/
│   ├── SolidWorksGeometryExtractor.cs  Tessellation, transforms and materials
│   ├── CoordinateConverter.cs          Unit scaling and normal normalisation
│   ├── GltfSceneWriter.cs              GLB writer (SharpGLTF)
│   ├── GlbUploader.cs                  Optional multipart upload of the GLB
│   └── Extracted*.cs / ExportOptions.cs  CAD-independent scene model
├── PluginSynode.csproj / PluginSynode.slnx
├── packages.config                 NuGet dependencies (SharpGLTF 1.0.6 and System.* packages)
└── app.config                      Binding redirects
```

## Requirements

- Windows x64 with SOLIDWORKS installed (the interop assemblies are referenced from
  `%ProgramW6432%\SOLIDWORKS Corp\SOLIDWORKS\api\redist`).
- .NET Framework 4.8 (Developer Pack for building).
- Visual Studio 2022 (or MSBuild) with NuGet package restore.

If SOLIDWORKS is installed in a non-default location, pass the interop folder to MSBuild:

```powershell
msbuild PluginSynode.csproj /restore /p:Configuration=Release /p:SolidWorksApiDir="D:\SOLIDWORKS Corp\SOLIDWORKS\api\redist"
```

## Build

1. Open `PluginSynode.slnx` in Visual Studio and restore NuGet packages.
2. Build the project (**Build > Build PluginSynode**). The add-in and its dependencies are
   written to `bin\Debug\` or `bin\Release\`.

From a Visual Studio Developer PowerShell:

```powershell
msbuild PluginSynode.csproj /t:Build /p:Configuration=Release
```

## Register the add-in

Run an elevated x64 Developer Command Prompt (or use the 64-bit `RegAsm.exe` directly):

```powershell
& "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\RegAsm.exe" "<path>\bin\Release\PluginSynode.dll" /codebase
```

Registration writes `HKLM\SOFTWARE\SolidWorks\AddIns\{d2717311-4a25-4677-877a-fa8d5ec18c71}`
(title "Synode Plugin") and enables the add-in at startup for the current user. Restart
SOLIDWORKS or reload the add-in from **Tools > Add-Ins**. The **Synode** command group has
**Export GLB**, **Login/Logout**, and **Upload to Synode** in that order. The upload command
is disabled until a valid session and a part or assembly are available.

If the machine already has the Synode add-in registered in HKLM but administrator access is
unavailable, generate a per-user COM override. Run the following in PowerShell from this
folder after building. It changes only this add-in's CLSID and ProgID for the current user:

```powershell
$regAsm = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\RegAsm.exe"
& $regAsm (Resolve-Path .\bin\Release\PluginSynode.dll) /codebase /regfile:bin\Release\PluginSynode.reg
(Get-Content bin\Release\PluginSynode.reg -Raw).Replace('HKEY_CLASSES_ROOT', 'HKEY_CURRENT_USER\Software\Classes') |
    Set-Content bin\Release\PluginSynode.user.reg -Encoding Ascii
reg import bin\Release\PluginSynode.user.reg
```

Check the effective path with `reg query "HKCR\CLSID\{d2717311-4a25-4677-877a-fa8d5ec18c71}\InprocServer32" /v CodeBase`.
It must point to the newly built Release DLL. Reload or restart SOLIDWORKS after changing it.

To unregister, run the same command with `/unregister` instead of `/codebase`.

## Configuration

The desktop client reads `%LOCALAPPDATA%\SynodeExporter\SolidWorks\settings.json`, then
`settings.json` beside the DLL. If neither exists it uses `https://synode-ai-test-dot-synode-rc.nn.r.appspot.com`, client ID
`synode-solidworks`, and locale `en`. Example production settings:

```json
{
  "synode_web_url": "https://your-synode-host.example",
  "synode_client_id": "synode-solidworks",
  "synode_locale": "en"
}
```

The web server must register `synode-solidworks` in its plugin API client list and set
`SYNODE_PLUGIN_AUTH_SECRET` in production. The SolidWorks session is encrypted with Windows
DPAPI for the current user in `%APPDATA%\SynodeExporter\SolidWorks\session.bin`.

The add-in uses `GET /plugin-api/health`, `POST /plugin-api/oauth/authorize` (from the
browser), `POST /plugin-api/oauth/token`, `GET /plugin-api/me`,
`POST /plugin-api/assets/uploads`, `PUT /plugin-api/assets/uploads/chunks/{index}`, and
`PUT /plugin-api/assets/{assetId}/thumbnail`. The server stores the GLB and thumbnail with
the existing media service and creates the Asset Library entry in the workspace selected
during authorization. Thumbnail capture uses the current SolidWorks viewport.

The local Export GLB command still works offline. Its conversion uses:

- `UnitScale` (default `1.0`): the SOLIDWORKS API works in metres, so the output is in metres.

No adjustable tessellation controls are exposed because the current SolidWorks exporter
uses a fixed tessellation configuration. Upload settings let the user edit the asset name;
the document, workspace, format, colors, and materials are shown for review.
