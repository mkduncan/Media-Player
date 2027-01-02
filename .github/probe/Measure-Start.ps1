param([string[]]$Exe, [string[]]$Label, [int]$Rounds, [string]$Clip)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
Add-Type -TypeDefinition @'
using System; using System.Runtime.InteropServices; using System.Text;
public static class Txt {
  [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr SendMessageTimeout(IntPtr h, uint m, IntPtr w, StringBuilder l, uint f, uint t, out IntPtr r);
  public static string Get(IntPtr h) { var b = new StringBuilder(256); IntPtr r; SendMessageTimeout(h, 0x000D, (IntPtr)256, b, 2, 2000, out r); return b.ToString(); }
}
'@
$all = @{}
foreach ($l in $Label) { $all[$l] = New-Object System.Collections.Generic.List[object] }
for ($i = 0; $i -lt $Rounds; $i++) {
    for ($k = 0; $k -lt $Exe.Count; $k++) {
        $dir = Join-Path $env:RUNNER_TEMP ("start_" + [Guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Path $dir | Out-Null
        [IO.File]::WriteAllText((Join-Path $dir 'settings.json'), '{"SettingsVersion":"11","PlayOnAdd":true,"ResumePlayback":false}')
        $env:MEDIAPLAYER_DATA_DIR = $dir
        $t = [Diagnostics.Stopwatch]::StartNew()
        $p = Start-Process -FilePath $Exe[$k] -ArgumentList "`"$Clip`"" -PassThru
        while ($t.ElapsedMilliseconds -lt 30000 -and $p.MainWindowHandle -eq [IntPtr]::Zero) { Start-Sleep -Milliseconds 10; $p.Refresh() }
        $window = $t.ElapsedMilliseconds
        $main = [System.Windows.Automation.AutomationElement]::FromHandle($p.MainWindowHandle)
        $handles = @{}
        foreach ($name in 'Elapsed time', 'Total duration') {
            $cond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, $name)
            $el = $null
            while ($t.ElapsedMilliseconds -lt 30000 -and -not $el) { $el = $main.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond) }
            $handles[$name] = [IntPtr]$el.Current.NativeWindowHandle
        }
        while ($t.ElapsedMilliseconds -lt 30000 -and [Txt]::Get($handles['Total duration']).Trim() -notmatch '00:10') { Start-Sleep -Milliseconds 5 }
        $opened = $t.ElapsedMilliseconds
        while ($t.ElapsedMilliseconds -lt 30000 -and [Txt]::Get($handles['Elapsed time']).Trim() -notmatch '00:01') { Start-Sleep -Milliseconds 5 }
        $all[$Label[$k]].Add([pscustomobject]@{ Window = $window; Opened = $opened; Second = $t.ElapsedMilliseconds })
        Stop-Process -Id $p.Id -Force
        $p.WaitForExit()
    }
}
function Get-Median($values) { $s = @($values | Sort-Object); $s[[int][Math]::Floor($s.Count / 2)] }
foreach ($l in $Label) {
    $r = $all[$l]
    "START $l rounds=$($r.Count) window=$(Get-Median $r.Window) opened=$(Get-Median $r.Opened) one_second=$(Get-Median $r.Second) max_opened=$(($r.Opened | Measure-Object -Maximum).Maximum) opened_all=$($r.Opened -join ',')"
}
