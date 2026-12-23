$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
$dist = Join-Path $PSScriptRoot 'dist'
New-Item -ItemType Directory -Path $dist -Force | Out-Null
Add-Type -AssemblyName System.IO.Compression.FileSystem

function Expand-BuildPackage($name, $package, $version, $expected) {
    $zip = "$dist\$name.zip"
    if (!(Test-Path $zip)) {
        $url = "https://api.nuget.org/v3-flatcontainer/$package/$version/$package.$version.nupkg"
        & curl.exe -fsSL --proto '=https' --retry 2 $url -o "$zip.part"
        if ($LASTEXITCODE) { throw "Download failed: $package" }
        Move-Item -LiteralPath "$zip.part" -Destination $zip -Force
    }
    if ((Get-FileHash $zip -Algorithm SHA256).Hash -ne $expected) { throw "Invalid package: $package" }
    [IO.Compression.ZipFile]::ExtractToDirectory($zip, "$tools\$name")
}

$tools = Join-Path $dist ([guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $tools | Out-Null
try {
    Expand-BuildPackage compiler microsoft.net.compilers.toolset 4.12.0 FE24EF31A6FFCB7C49383D2FD362763DEE291AD9B9D98CC0C19EF80203B99EBC
    Expand-BuildPackage refs microsoft.netframework.referenceassemblies.net48 1.0.3 8A7E348538E7EB91351696911689F49E3D4F63F8BAB517432BBE159B8B1104A2
    $refs = 'mscorlib','System','System.Core','System.Net.Http','System.Web.Extensions','System.Windows.Forms','System.ServiceProcess','System.Xaml','PresentationFramework','PresentationCore','WindowsBase','System.Drawing','System.Xml','System.Runtime.Serialization' |
        ForEach-Object { "/r:$tools\refs\build\.NETFramework\v4.8\$_.dll" }
    $file = 'Betrika-Portable-6.3-GUI.exe'
    $xaml = [IO.File]::ReadAllText("$PSScriptRoot\Main.xaml").Replace([string][char]13,'')
    [IO.File]::WriteAllText("$dist\Main.xaml",$xaml)
    & "$tools\compiler\tasks\net472\csc.exe" /nologo /target:winexe /platform:anycpu /deterministic+ /optimize+ /debug- /noconfig /nostdlib+ /codepage:65001 @refs /resource:dist/Main.xaml,Main.xaml "/out:dist\$file" Betrika.cs UI.cs
    if ($LASTEXITCODE) { throw 'Compilation failed' }
    $test = Start-Process "$dist\$file" -ArgumentList '--ui-test' -WorkingDirectory $tools -PassThru -Wait -WindowStyle Hidden
    if ($test.ExitCode) { throw "GUI self-test failed ($($test.ExitCode))" }
    Get-Content "$tools\checks.txt" -Encoding UTF8
    $hash = (Get-FileHash "$dist\$file" -Algorithm SHA256).Hash.ToLowerInvariant()
    "$hash  $file" | Set-Content "$dist\SHA256SUMS.txt" -Encoding ASCII
    Write-Output "$hash  $file"
} finally {
    if ((Split-Path $tools -Parent) -eq $dist -and (Split-Path $tools -Leaf) -match '^[a-f0-9]{32}$') {
        Remove-Item -LiteralPath $tools -Recurse -Force
    }
}
