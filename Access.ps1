# Embedded local wizard. No configuration is applied on startup.
param([string]$Server, [string]$Operation)
$ErrorActionPreference = 'Stop'
function Test-BetrikaAddress([string]$Address) {
    $ip = $null
    if (![Net.IPAddress]::TryParse($Address,[ref]$ip)) { return $false }
    $b = $ip.GetAddressBytes()
    return ($ip.ToString() -ceq $Address -and $b.Length -eq 4 -and $b[0] -eq 100 -and $b[1] -ge 64 -and $b[1] -le 127)
}
function Test-BetrikaPort($Filter) {
    if ($Filter.Protocol -notin @('Any','TCP','6','256')) { return $false }
    foreach ($p in $Filter.LocalPort) {
        if ($p -in @('Any','22')) { return $true }
        if ($p -match '^(\d+)-(\d+)$' -and [int]$Matches[1] -le 22 -and [int]$Matches[2] -ge 22) { return $true }
    }
    return $false
}
function Assert-BetrikaRule($Rule,$Ports,$Scope,$From,$To) {
    if ($Rule.Direction -ne 'Inbound' -or $Rule.Action -ne 'Allow' -or $Rule.Description -cne 'Betrika Portable v6.5 / scoped TCP' -or
        $Ports.Protocol -notin @('TCP','6') -or ($Ports.LocalPort -join ',') -ne '22' -or
        ($Scope.LocalAddress -join ',') -ne $To -or ($Scope.RemoteAddress -join ',') -ne $From) { throw 'Правило изменено или принадлежит другой программе.' }
}
if ($Operation -eq 'fixture') {
    if (!(Test-BetrikaAddress ((@(100)*4) -join '.')) -or (Test-BetrikaAddress '0.0.0.0') -or (Test-BetrikaAddress 'Any') -or (Test-BetrikaAddress '10.0.0.0/8')) { throw 'address' }
    if (!(Test-BetrikaPort @{Protocol='TCP';LocalPort='20-25'}) -or !(Test-BetrikaPort @{Protocol='Any';LocalPort='Any'}) -or (Test-BetrikaPort @{Protocol='UDP';LocalPort='22'})) { throw 'port' }
    $r=@{Direction='Inbound';Action='Allow';Description='Betrika Portable v6.5 / scoped TCP'}
    $f=@{Protocol='TCP';LocalPort='22'}
    $scope=@{RemoteAddress='peer';LocalAddress='device'}
    Assert-BetrikaRule $r $f $scope peer device
    $rejected=$false
    try { Assert-BetrikaRule $r $f $scope other device } catch { $rejected=$true }
    if (!$rejected) { throw 'ownership' }
    'Firewall fixtures OK'
    return
}
try {
    if ($Operation -eq 'keys') {
        Write-Host 'ПК' ([Environment]::MachineName) '   Пользователь' ([Security.Principal.WindowsIdentity]::GetCurrent().Name)
        $count=0
        foreach ($type in 'ed25519','ecdsa','rsa') {
            $file=Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) ('ssh\ssh_host_'+$type+'_key.pub')
            if (!(Test-Path -LiteralPath $file -PathType Leaf)) { continue }
            if ((Get-Item -LiteralPath $file).Attributes -band [IO.FileAttributes]::ReparsePoint) { continue }
            $result=& (Join-Path ([Environment]::SystemDirectory) 'OpenSSH\ssh-keygen.exe') -l -E sha256 -f $file
            if (!$LASTEXITCODE -and $result -match 'SHA256:[a-zA-Z0-9+/]+') { Write-Host $type $Matches[0]; $count++ }
        }
        if (!$count) { throw 'Штатные файлы публичных ключей не найдены. Не подтверждайте вход.' }
        return
    }
    if ($Operation -notin @('add','remove') -or ![Environment]::UserInteractive) { throw 'Недопустимое действие' }
    $ts=Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'Tailscale\tailscale.exe'
    $id='Betrika-Portable-65-SSH'
    $entry=Get-NetFirewallRule -PolicyStore PersistentStore -Name $id -ErrorAction SilentlyContinue
    if ($Operation -eq 'remove') {
        if (!$entry -or $entry.DisplayName -notmatch '^Betrika SSH ([0-9.]+) -> ([0-9.]+)$') { throw 'Нет собственного правила.' }
        $from=$Matches[1]
        $to=$Matches[2]
        if (!(Test-BetrikaAddress $from) -or !(Test-BetrikaAddress $to)) { throw 'Недопустимый адрес.' }
        Assert-BetrikaRule $entry ($entry | Get-NetFirewallPortFilter) ($entry | Get-NetFirewallAddressFilter) $from $to
        Write-Host $entry.DisplayName ' TCP 22'
        if ((Read-Host 'Удалить только это правило? Введите REMOVE') -ceq 'REMOVE') {
            $entry | Remove-NetFirewallRule -Confirm:$false
            Write-Host 'Локальное правило удалено. Проверьте остальные правила и ShieldsUp.'
        }
        return
    }
    if ($entry) { throw 'Правило уже существует. Сначала проверьте его в wf.msc.' }
    if ($Server -notmatch '^https://[a-zA-Z0-9.-]+(:[0-9]+)?$' -or ([uri]$Server).Host -match '(^|\.)tailscale\.com$') { throw 'Требуется свой Headscale.' }
    function Get-BetrikaNetwork {
        $status=& $ts status --json | ConvertFrom-Json
        if ($LASTEXITCODE -or $status.BackendState -ne 'Running') { throw 'VPN не подключён' }
        $prefs=& $ts debug prefs | ConvertFrom-Json
        if ($LASTEXITCODE -or $prefs.ControlURL.TrimEnd('/') -ne $Server) { throw 'Профиль изменён' }
        $local=@($status.TailscaleIPs | Where-Object { Test-BetrikaAddress $_ })
        if ($local.Count -ne 1) { throw 'Нет единственного локального VPN IPv4' }
        $addr=Get-NetIPAddress -AddressFamily IPv4 -IPAddress $local[0]
        if ($addr.InterfaceAlias -ne 'Tailscale' -or $addr.AddressState -ne 'Preferred') { throw 'Проверьте интерфейс Tailscale' }
        $peers=@($status.Peer.PSObject.Properties.Value | Where-Object { $_.Online } | ForEach-Object { $_.TailscaleIPs })
        [pscustomobject]@{IP=$local[0];Peers=$peers;Shields=$prefs.ShieldsUp}
    }
    $net=Get-BetrikaNetwork
    $to=$net.IP
    Write-Host 'Headscale' $Server '   ПК' ([Environment]::MachineName) '   IP' $to '   ShieldsUp' $net.Shields
    $from=Read-Host 'Укажите один VPN IPv4 доверенного администратора, предварительно сверенный в Headscale'
    if (!(Test-BetrikaAddress $from) -or $from -eq $to -or $from -notin $net.Peers) { throw 'Нужен один активный узел этой сети.' }
    Write-Host 'Разрешить входящий TCP только через Tailscale:' $from '->' $to 'порт 22. Правило останется после выхода.'
    if ((Read-Host 'Подтвердите проверку ACL на сервере и создание правила словом ALLOW') -cne 'ALLOW') { return }
    if (Get-NetFirewallProfile -PolicyStore ActiveStore | Where-Object { $_.Enabled -ne 'True' -or $_.DefaultInboundAction -eq 'Allow' }) { throw 'Проверьте профили брандмауэра.' }
    $ports=Get-NetFirewallRule -PolicyStore ActiveStore -Enabled True -Direction Inbound | Get-NetFirewallPortFilter
    foreach ($port in $ports) {
        if (!(Test-BetrikaPort $port)) { continue }
        $rule=Get-NetFirewallRule -AssociatedNetFirewallPortFilter $port
        $app=$rule | Get-NetFirewallApplicationFilter
        $svc=$rule | Get-NetFirewallServiceFilter
        if ($app.Program -ne 'Any' -and $app.Program -notlike '*\sshd.exe') { continue }
        if ($svc.Service -notin @('Any','sshd')) { continue }
        throw ('Возможный конфликт TCP 22. Проверьте правило в wf.msc: '+$rule.DisplayName)
    }
    $check=Get-BetrikaNetwork
    if ($check.IP -ne $to -or $from -notin $check.Peers) { throw 'Сеть изменилась.' }
    $listener=Get-NetTCPConnection -LocalPort 22 -State Listen | Where-Object { $_.LocalAddress -in @($to,'0.0.0.0') -and (Get-Process -Id $_.OwningProcess).ProcessName -eq 'sshd' }
    if (!$listener) { throw 'sshd не слушает TCP 22 на выбранном IPv4.' }
    $label='Betrika SSH '+$from+' -> '+$to
    $rule=New-NetFirewallRule -PolicyStore PersistentStore -Name $id -DisplayName $label -Description 'Betrika Portable v6.5 / scoped TCP' -Direction Inbound -Action Allow -InterfaceAlias Tailscale -Protocol TCP -LocalPort 22 -LocalAddress $to -RemoteAddress $from -Service sshd -Profile Any -EdgeTraversalPolicy Block
    $effective=Get-NetFirewallRule -PolicyStore ActiveStore -Name $id
    Assert-BetrikaRule $effective ($effective | Get-NetFirewallPortFilter) ($effective | Get-NetFirewallAddressFilter) $from $to
    Write-Host 'Правило создано. ShieldsUp и другие правила не изменены.'
} catch { Write-Warning $_.Exception.Message }
finally { [void](Read-Host 'Enter для закрытия') }
