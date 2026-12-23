param([ValidateSet("Lite","Full","Both")][string]$Edition="Lite")
$ErrorActionPreference="Stop"
Set-Location -LiteralPath $PSScriptRoot
$compiler="$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if(!(Test-Path $compiler)){throw "Install .NET Framework 4.8 (Windows x64)"}
New-Item dist -ItemType Directory -Force | Out-Null
foreach($kind in "Lite","Full"){
    if($Edition -ne "Both" -and $Edition -ne $kind){continue}
    $opts=@()
    if($kind -eq "Full"){
        $name="tailscale-setup-full-1.106.6.exe"
        $pkg="vendor\$name"
        New-Item vendor -ItemType Directory -Force | Out-Null
        if(!(Test-Path $pkg)){
            Invoke-WebRequest "https://pkgs.tailscale.com/stable/$name" -OutFile $pkg -UseBasicParsing
        }
        $sig=Get-AuthenticodeSignature $pkg
        if($sig.Status -ne "Valid" -or $sig.SignerCertificate.Subject -notmatch 'CN=Tailscale Inc\.'){throw "Check Tailscale signature"}
        if((Get-FileHash $pkg).Hash -ne "AB034EFF1F5B85F0D0EF884DE7E9607178533E5D850207E77E2B4DBEDFCEB987"){throw "Check installer hash"}
        $opts=@("/define:FULL","/resource:$pkg,TailscaleSetup")
    }
    $target="dist\Betrika-Portable-6.0-$kind.exe"
    & $compiler /nologo /target:exe /platform:anycpu /optimize+ /r:System.Net.Http.dll /r:System.Web.Extensions.dll /r:System.Windows.Forms.dll /r:System.ServiceProcess.dll @opts "/out:$target" Betrika.cs
    if($LASTEXITCODE){throw "Compilation failed"}
    & ".\$target" --self-test
    if($LASTEXITCODE){throw "Self-test failed"}
    Get-FileHash $target | Format-List Hash,Path
}
