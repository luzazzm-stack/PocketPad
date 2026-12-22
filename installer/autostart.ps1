# Registers (or removes) the "PocketPad" sign-in task: starts PocketPad for PC in the tray
# with admin rights and no UAC prompt, so phones (Wi-Fi or USB) can connect right after a
# restart. Battery limits are switched off - Windows' default would skip it on a laptop.
#   autostart.ps1 -Exe "C:\Program Files\PocketPad\PocketPad for PC.exe"   (install)
#   autostart.ps1 -Remove                                                  (uninstall)
# Exit codes: 0 done, 1 could not register, 2 not available (the user is not an administrator).
param([string]$Exe, [switch]$Remove)
$ErrorActionPreference = "Stop"
$name = "PocketPad"

# Task Scheduler's "highest" level gives a standard user nothing extra, and PocketPad needs
# elevation, so their task would fail with error 740 at every sign-in without a word.
# True unless we can tell that this user has no administrator rights.
function Test-CanElevate([string]$account) {
    try {
        $sid = (New-Object System.Security.Principal.NTAccount($account)).Translate([System.Security.Principal.SecurityIdentifier])
        # Setup is elevated as this same person: they are an administrator.
        if ($sid -eq [System.Security.Principal.WindowsIdentity]::GetCurrent().User) { return $true }
        # Otherwise another account's password was typed. Look for this one in the
        # Administrators group (found by SID: its name differs between languages).
        $admins = New-Object System.Security.Principal.SecurityIdentifier("S-1-5-32-544")
        $group = $admins.Translate([System.Security.Principal.NTAccount]).Value.Split('\')[-1]
        foreach ($member in ([ADSI]"WinNT://./$group,group").psbase.Invoke("Members")) {
            $bytes = $member.GetType().InvokeMember("objectSid", "GetProperty", $null, $member, $null)
            if ($sid -eq (New-Object System.Security.Principal.SecurityIdentifier([byte[]]$bytes, 0))) { return $true }
        }
        return $false
    } catch {
        return $true   # cannot tell: register as before
    }
}

if ($Remove) {
    Unregister-ScheduledTask -TaskName $name -Confirm:$false -ErrorAction SilentlyContinue
    exit 0
}
$user = (Get-CimInstance Win32_ComputerSystem).UserName   # the person signed in, not the elevating admin
if (-not $user) { $user = "$env:USERDOMAIN\$env:USERNAME" }
if (-not (Test-CanElevate $user)) {
    # an earlier install may have left a task that can never run
    Unregister-ScheduledTask -TaskName $name -Confirm:$false -ErrorAction SilentlyContinue
    Write-Output "Start at sign-in is not available: $user is not an administrator."
    exit 2
}
$action    = New-ScheduledTaskAction -Execute $Exe -Argument "--tray"
$trigger   = New-ScheduledTaskTrigger -AtLogOn -User $user
$principal = New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Highest
$settings  = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
                 -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew -StartWhenAvailable
Register-ScheduledTask -TaskName $name -Action $action -Trigger $trigger -Principal $principal `
    -Settings $settings -Description "Starts PocketPad for PC in the tray at sign-in." -Force | Out-Null
