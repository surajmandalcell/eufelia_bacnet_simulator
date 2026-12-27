#requires -Version 7.2
# Run on the mounted bootfs of a fresh Raspberry Pi OS Lite 64-bit Bookworm image.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Bootfs,
    [Parameter(Mandatory)][string]$Ssid,
    [Parameter(Mandatory)][SecureString]$WifiPassword,
    [Parameter(Mandatory)][string]$Country,
    [Parameter(Mandatory)][string]$SshPublicKey,
    [string]$UserName = 'student'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = (Get-Item -LiteralPath $Bootfs).FullName
$utf8 = [Text.UTF8Encoding]::new($false)
$cmdPath = Join-Path $root 'cmdline.txt'
$cmd = [IO.File]::ReadAllText($cmdPath).TrimEnd()
if (!(Test-Path -LiteralPath (Join-Path $root 'config.txt') -PathType Leaf) -or
    $cmd -notmatch '(^|\s)root=' -or $cmd -match '[\r\n]|(^|\s)systemd\.(run|unit)') {
    throw 'Select a fresh, uncustomized Raspberry Pi OS Bookworm bootfs.'
}
foreach ($name in 'ssh','ssh.txt','userconf','userconf.txt','firstrun.sh','lab.nmconnection','user-data') {
    if (Test-Path -LiteralPath (Join-Path $root $name)) {
        throw "Existing customization ($name). Start with an uncustomized Bookworm card."
    }
}

$Country = $Country.ToUpperInvariant()
if ($Country -cnotmatch '\A[A-Z]{2}\z' -or $UserName -cnotmatch '\A[a-z][a-z0-9_-]{0,30}\z' -or $UserName -eq 'root') {
    throw 'Use a two-letter Wi-Fi country and a lowercase, non-root login name.'
}
if ($SshPublicKey.Trim() -cnotmatch '\A(ssh-ed25519|ssh-rsa|ecdsa-sha2-nistp(?:256|384|521)) +([A-Za-z0-9+/]+={0,2})(?: [^\r\n]*)?\z') {
    throw 'Supply one OpenSSH public key line from a .pub file.'
}
$key = "$($Matches[1]) $($Matches[2])"
$key | ssh-keygen -l -f - | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'OpenSSH rejected the public key.' }

$ssidBytes = $utf8.GetBytes($Ssid)
if ($ssidBytes.Length -notin 1..32) { throw 'SSID must contain 1 to 32 UTF-8 bytes.' }
# Derive the WPA2 PSK locally. Treat the resulting profile as a credential.
$pass = [Net.NetworkCredential]::new('', $WifiPassword).Password
try {
    if ($pass -cnotmatch '\A[ -~]{8,63}\z') { throw 'Use an 8 to 63 character printable ASCII WPA2 passphrase.' }
    $psk = [Security.Cryptography.Rfc2898DeriveBytes]::Pbkdf2(
        $pass, $ssidBytes, 4096, [Security.Cryptography.HashAlgorithmName]::SHA1, 32)
} finally { $pass = $null }

# NetworkManager accepts the SSID as a byte list, including spaces and punctuation.
$profile = @"
[connection]
id=eufelia-lab
uuid=$([guid]::NewGuid())
type=wifi
autoconnect=true
[wifi]
mode=infrastructure
ssid=$($ssidBytes -join ';');
[wifi-security]
key-mgmt=wpa-psk
psk=$([Convert]::ToHexString($psk).ToLowerInvariant())
[ipv4]
method=auto
[ipv6]
method=auto
"@

$firstRun = @'
#!/bin/sh
set -eu
umask 077
cd /boot/firmware
custom=/usr/lib/raspberrypi-sys-mods/imager_custom
test -x "$custom"
test -x /usr/lib/userconf-pi/userconf
/usr/lib/userconf-pi/userconf '__USER__' '*'
"$custom" set_hostname eufelia-pi
"$custom" enable_ssh -k '__PUBLIC_KEY__'
"$custom" set_wlan_country '__COUNTRY__'
install -o root -g root -m 600 lab.nmconnection /etc/NetworkManager/system-connections/eufelia_lab.nmconnection
sed -i 's| systemd.run=/boot/firmware/firstrun.sh systemd.run_success_action=reboot systemd.unit=kernel-command-line.target||' cmdline.txt
unlink /boot/firmware/lab.nmconnection
unlink /boot/firmware/userconf.txt
unlink /boot/firmware/firstrun.sh
sync
'@
$firstRun = $firstRun.Replace('__USER__', $UserName).Replace('__COUNTRY__', $Country).Replace('__PUBLIC_KEY__', $key)
$flags = 'systemd.run=/boot/firmware/firstrun.sh systemd.run_success_action=reboot systemd.unit=kernel-command-line.target'

function Write-BootFile([string]$Name, [string]$Content) {
    [IO.File]::WriteAllText((Join-Path $root $Name), $Content.Replace("`r", '').TrimEnd() + [char]10, $utf8)
}

Write-BootFile 'lab.nmconnection' $profile
Write-BootFile 'firstrun.sh' $firstRun
Write-BootFile 'userconf.txt' "${UserName}:*"
[IO.File]::WriteAllBytes((Join-Path $root 'ssh'), [byte[]]::new(0))
Write-BootFile 'cmdline.txt' "$cmd $flags"
Write-Host "Prepared $root for $UserName@eufelia-pi.local. Eject safely and allow the first reboot."
