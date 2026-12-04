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

    if ($Screenshot) {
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
        }
        finally {
            $graphics.Dispose()
            $bitmap.Dispose()
        }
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
    if (!$window.Current.BoundingRectangle.Height -or $window.Current.BoundingRectangle.Height -gt 770) {
        throw 'The settings window did not use the compact default height.'
    }

    if (!$app.CloseMainWindow()) { throw 'Could not send the window close request.' }
    Wait-Until {
        $app.Refresh()
        if ($app.HasExited) { throw 'Closing settings also exited the tray application.' }
        $app.MainWindowHandle -eq [IntPtr]::Zero
    } 'Closing settings did not hide the window.'
    Write-Output 'OK: compact settings window, tabs, password reveal and close to tray.'
}
finally {
    if (!$app.HasExited) {
        $app.Kill()
        $app.WaitForExit()
    }
    $app.Dispose()
}
