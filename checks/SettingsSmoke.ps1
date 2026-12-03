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
        $bounds = $window.Current.BoundingRectangle
        $bitmap = [Drawing.Bitmap]::new([int]$bounds.Width, [int]$bounds.Height)
        $graphics = [Drawing.Graphics]::FromImage($bitmap)
        try {
            $graphics.CopyFromScreen([int]$bounds.Left, [int]$bounds.Top, 0, 0, $bitmap.Size)
            $bitmap.Save($Screenshot, [Drawing.Imaging.ImageFormat]::Png)
        }
        finally {
            $graphics.Dispose()
            $bitmap.Dispose()
        }
    }

    if (!$app.CloseMainWindow()) { throw 'Could not send the window close request.' }
    Wait-Until {
        $app.Refresh()
        if ($app.HasExited) { throw 'Closing settings also exited the tray application.' }
        $app.MainWindowHandle -eq [IntPtr]::Zero
    } 'Closing settings did not hide the window.'
    Write-Output 'OK: settings window title, password reveal and close to tray.'
}
finally {
    if (!$app.HasExited) {
        $app.Kill()
        $app.WaitForExit()
    }
    $app.Dispose()
}
