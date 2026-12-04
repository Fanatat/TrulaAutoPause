param(
    [Parameter(Mandatory = $true)][string]$Executable,
    [string]$Screenshot
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -AssemblyName System.Drawing

function Wait-Until($condition, [string]$failure, [int]$seconds = 10) {
    $timeout = [Diagnostics.Stopwatch]::StartNew()
    do {
        if (& $condition) { return }
        Start-Sleep -Milliseconds 150
    } while ($timeout.Elapsed.TotalSeconds -lt $seconds)
    throw $failure
}

function Find-Control($window, [string]$automationId) {
    $condition = [Windows.Automation.PropertyCondition]::new(
        [Windows.Automation.AutomationElement]::AutomationIdProperty, $automationId)
    return $window.FindFirst([Windows.Automation.TreeScope]::Descendants, $condition)
}

$app = Start-Process -FilePath (Resolve-Path $Executable).Path -PassThru
try {
    Wait-Until {
        $app.Refresh()
        if ($app.HasExited) { throw "The GUI process exited with code $($app.ExitCode)." }
        $app.MainWindowTitle.StartsWith('TrulaAutoPause by fanatat')
    } 'The settings window did not appear with the expected title.' 30

    $window = [Windows.Automation.AutomationElement]::FromHandle($app.MainWindowHandle)
    Wait-Until { $null -ne (Find-Control $window 'PasswordReveal') } 'The password control did not load.'
    $automation = (Find-Control $window 'AutomationToggle').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern)
    $initialAutomation = $automation.Current.ToggleState
    $automation.Toggle()
    Wait-Until { $automation.Current.ToggleState -ne $initialAutomation } 'The automation switch did not change state.'
    $automation.Toggle()
    Wait-Until { $automation.Current.ToggleState -eq $initialAutomation } 'The automation switch did not restore its state.'

    $openNotices = Find-Control $window 'OpenNotifications'
    $openNotices.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    Wait-Until { $null -ne (Find-Control $window 'NotificationsHeading') } 'Notifications did not open.'
    $popups = (Find-Control $window 'NotificationPopups').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern)
    $initialPopups = $popups.Current.ToggleState
    $popups.Toggle()
    Wait-Until { $popups.Current.ToggleState -ne $initialPopups } 'The notification switch did not change state.'
    $popups.Toggle()
    Wait-Until { $popups.Current.ToggleState -eq $initialPopups } 'The notification switch did not restore its state.'
    (Find-Control $window 'BackFromNotifications').GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    Wait-Until { $null -ne (Find-Control $window 'PasswordReveal') } 'Returning from notifications did not restore the settings tab.'

    $masked = Find-Control $window 'PasswordMasked'
    if (!$masked -or !$masked.Current.IsPassword) { throw 'The password was not masked initially.' }

    $reveal = Find-Control $window 'PasswordReveal'
    $reveal.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    Wait-Until {
        $plain = Find-Control $window 'PasswordVisible'
        $plain -and !$plain.Current.IsOffscreen
    } 'The password button did not reveal the field.'
    $reveal.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    Wait-Until {
        $maskedAgain = Find-Control $window 'PasswordMasked'
        $maskedAgain -and !$maskedAgain.Current.IsOffscreen
    } 'The password button did not restore masking.'

    $previousLeft = [double]::NegativeInfinity
    foreach ($id in @('ConnectionTab', 'SignalTab', 'AutomationTab')) {
        $tab = Find-Control $window $id
        if (!$tab -or $tab.Current.BoundingRectangle.Left -le $previousLeft) {
            throw 'Settings tabs must be arranged in setup order.'
        }
        $previousLeft = $tab.Current.BoundingRectangle.Left
    }

    foreach ($page in @(@('SignalTab', 'ObsInputs'), @('AutomationTab', 'PlaybackMode'))) {
        $tab = Find-Control $window $page[0]
        if (!$tab) { throw "Missing settings tab $($page[0])." }
        $tab.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        Wait-Until {
            $content = Find-Control $window $page[1]
            $content -and !$content.Current.IsOffscreen
        } "Switching to $($page[0]) did not display its settings."
    }

    $shortcut = Find-Control $window 'AutomationShortcut'
    if (!$shortcut -or $shortcut.Current.IsOffscreen) { throw 'The automation shortcut is missing from the Automation tab.' }

    if ($Screenshot) {
        $selectedTab = Find-Control $window 'AutomationTab'
        Start-Sleep -Milliseconds 200

        Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class SettingsCapture
{
    [DllImport("user32.dll")]
    public static extern bool PrintWindow(IntPtr window, IntPtr target, uint flags);
}
'@
        $bounds = $window.Current.BoundingRectangle
        $bitmap = [Drawing.Bitmap]::new([int]$bounds.Width, [int]$bounds.Height,
            [Drawing.Imaging.PixelFormat]::Format24bppRgb)
        $graphics = [Drawing.Graphics]::FromImage($bitmap)
        try {
            $deviceContext = $graphics.GetHdc()
            try {
                $printed = [SettingsCapture]::PrintWindow($app.MainWindowHandle, $deviceContext, 2)
            }
            finally {
                $graphics.ReleaseHdc($deviceContext)
            }
            $pixel = $bitmap.GetPixel(5, 65)
            if (!$printed -or ($pixel.R -lt 8 -and $pixel.G -lt 8 -and $pixel.B -lt 8)) {
                $graphics.CopyFromScreen([int]$bounds.Left, [int]$bounds.Top, 0, 0, $bitmap.Size)
            }
            $bitmap.Save($Screenshot, [Drawing.Imaging.ImageFormat]::Png)

            $tabBounds = $selectedTab.Current.BoundingRectangle
            $right = [int]($tabBounds.Right - $bounds.Left)
            $middle = [int]($tabBounds.Top - $bounds.Top + $tabBounds.Height / 2)
            $hasRightBorder = $false
            for ($x = [Math]::Max(0, $right - 20); $x -le [Math]::Min($bitmap.Width - 1, $right + 2); $x++) {
                $edge = $bitmap.GetPixel($x, $middle)
                if ($edge.B -ge 210 -and $edge.G -ge 145 -and $edge.B -ge ($edge.R + 75)) {
                    $hasRightBorder = $true
                    break
                }
            }
            if (!$hasRightBorder) { throw 'The selected tab is missing its right outline.' }
        }
        finally {
            $graphics.Dispose()
            $bitmap.Dispose()
        }
    }

    if (!$window.Current.BoundingRectangle.Height -or $window.Current.BoundingRectangle.Height -gt 770) {
        throw 'The settings window did not use the compact default height.'
    }

    if (!$app.CloseMainWindow()) { throw 'Could not send the window close request.' }
    Wait-Until {
        $app.Refresh()
        if ($app.HasExited) { throw 'Closing settings also exited the tray application.' }
        $app.MainWindowHandle -eq [IntPtr]::Zero
    } 'Closing settings did not hide the window.'
    Write-Output 'OK: automation switch, shortcut location, notifications, tab outline, password reveal and close to tray.'
}
finally {
    if (!$app.HasExited) {
        $app.Kill()
        $app.WaitForExit()
    }
    $app.Dispose()
}
