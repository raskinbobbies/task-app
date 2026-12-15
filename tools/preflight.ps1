# Read-only checks before running Task on a PC. Changes nothing. Each line is OK or says what to do.
#   powershell -ExecutionPolicy Bypass -File preflight.ps1
# Quit Task first, or its own shortcuts show as taken. Works in Windows PowerShell 5.1.

$script:problems = 0

function Pass($name) { Write-Host "OK    $name" -ForegroundColor Green }
function Fix($name, $todo) {
    $script:problems++
    Write-Host "TODO  $name -> $todo" -ForegroundColor Yellow
}

# Visual C++ 2015-2022 x64 runtime
# (The 64-bit registry view by name: 32-bit PowerShell would otherwise be shown the 32-bit one.)
try {
    $hklm = [Microsoft.Win32.RegistryKey]::OpenBaseKey(
        [Microsoft.Win32.RegistryHive]::LocalMachine, [Microsoft.Win32.RegistryView]::Registry64)
    $vc = $hklm.OpenSubKey('SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64')
    if ($vc -and $vc.GetValue('Installed') -eq 1) { Pass 'Visual C++ runtime' }
    else { Fix 'Visual C++ runtime' "install Microsoft's 'Visual C++ Redistributable 2015-2022 x64' (may need IT)." }
}
catch { Fix 'Visual C++ runtime' 'could not check; see Apps for "Visual C++ 2015-2022 Redistributable (x64)".' }

# Vulkan loader (the model uses the GPU through it)
if (Test-Path (Join-Path $env:SystemRoot 'System32\vulkan-1.dll')) { Pass 'Vulkan (vulkan-1.dll)' }
else { Fix 'Vulkan (vulkan-1.dll)' 'missing: the model will run on the CPU, which is slower.' }

# Classic Outlook, and the New Outlook switch
if (Test-Path 'Registry::HKEY_CLASSES_ROOT\Outlook.Application\CLSID') { Pass 'Classic Outlook installed' }
else { Fix 'Classic Outlook installed' "not found. Task can't read New Outlook." }
$pref = Get-ItemProperty 'HKCU:\Software\Microsoft\Office\16.0\Outlook\Preferences' -ErrorAction SilentlyContinue
if ($pref -and $pref.UseNewOutlook -eq 1) {
    Fix 'New Outlook off' "turn the 'New Outlook' toggle off. Task can't read New Outlook."
}
else { Pass 'New Outlook not switched on (check the toggle if Outlook looks new)' }
if (Get-Process -Name OUTLOOK -ErrorAction SilentlyContinue) { Pass 'Classic Outlook open' }
else { Fix 'Classic Outlook open' 'open it before starting Task.' }

# AC power
try {
    Add-Type -AssemblyName System.Windows.Forms -ErrorAction Stop
    if ([System.Windows.Forms.SystemInformation]::PowerStatus.PowerLineStatus -eq 'Offline') {
        Fix 'Plugged in' 'plug in: the model only reads mail on AC power.'
    }
    else { Pass 'Plugged in' }
}
catch { Fix 'Plugged in' 'could not check; make sure the laptop is on AC power.' }

# The three default shortcuts: register each and release it at once.
try {
    Add-Type -Namespace TaskPreflight -Name Keys -ErrorAction Stop -MemberDefinition @'
[DllImport("user32.dll", SetLastError = true)]
public static extern bool RegisterHotKey(System.IntPtr hWnd, int id, uint modifiers, uint key);
[DllImport("user32.dll")]
public static extern bool UnregisterHotKey(System.IntPtr hWnd, int id);
'@
    # Modifiers: Alt 1, Ctrl 2, Shift 4, Win 8. Keys: virtual-key codes.
    $hotkeys = @(
        @{ Name = 'Ctrl+Alt+Space'; Modifiers = 3; Key = 0x20 },
        @{ Name = 'Ctrl+Alt+V'; Modifiers = 3; Key = 0x56 },
        @{ Name = 'Win+Shift+A'; Modifiers = 12; Key = 0x41 }
    )
    foreach ($h in $hotkeys) {
        if ([TaskPreflight.Keys]::RegisterHotKey([IntPtr]::Zero, 1, $h.Modifiers, $h.Key)) {
            [void][TaskPreflight.Keys]::UnregisterHotKey([IntPtr]::Zero, 1)
            Pass "Shortcut $($h.Name) free"
        }
        else {
            Fix "Shortcut $($h.Name) free" 'taken (quit Task if it is running); else change it in Task Settings.'
        }
    }
}
catch { Fix 'Shortcuts free' 'could not check; press each one and see that nothing happens.' }

# The only network call in this script: a HEAD request to the model host. No data is sent.
try {
    $ProgressPreference = 'SilentlyContinue'
    [Net.ServicePointManager]::SecurityProtocol =
        [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
    Invoke-WebRequest -Uri 'https://huggingface.co' -Method Head -UseBasicParsing -TimeoutSec 20 -ErrorAction Stop |
        Out-Null
    Pass 'huggingface.co reachable'
}
catch {
    Fix 'huggingface.co reachable' 'blocked or offline: download the model elsewhere and import it (docs\MODEL.md).'
}

Write-Host ''
if ($script:problems -eq 0) { Write-Host 'All checks passed.'; exit 0 }
Write-Host "$($script:problems) thing(s) to do."
exit 1
