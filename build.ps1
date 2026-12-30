# Builds CanoeShelf.exe with the C# compiler that ships with Windows. Nothing to install.
param([string]$Out = 'dist')
$ErrorActionPreference = 'Stop'
$net = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"
Push-Location $PSScriptRoot
try {
    New-Item -ItemType Directory -Force $Out | Out-Null
    $resources = 'index.html', 'app.css', 'app.js', 'inter.woff2', 'icon.png', 'app.ico' | ForEach-Object { "/resource:ui\$_,$_" }
    & "$net\csc.exe" /nologo /optimize+ /target:winexe /platform:x64 "/out:$Out\CanoeShelf.exe" /win32icon:ui\app.ico /win32manifest:src\app.manifest `
        /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.Security.dll /r:System.Web.Extensions.dll `
        $resources src\*.cs
    if ($LASTEXITCODE -ne 0) { throw 'Build failed' }
    Get-Item "$Out\CanoeShelf.exe" | Select-Object Name, Length
} finally { Pop-Location }
