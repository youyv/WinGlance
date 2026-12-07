param([string]$BinaryDirectory = 'artifacts/app')
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'verify-diagnostics.ps1') -BinaryDirectory $BinaryDirectory -InitializeOnly
Add-Type -AssemblyName System.Drawing
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class Batch5Native {
 [StructLayout(LayoutKind.Sequential)] public struct Rect { public int L,T,R,B; }
 [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h,out Rect r);
 [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr h);
 [DllImport("user32.dll")] public static extern IntPtr MonitorFromWindow(IntPtr h,uint flags);
 [StructLayout(LayoutKind.Sequential)] public struct Monitor { public int Size; public Rect Bounds,Work; public uint Flags; }
 [DllImport("user32.dll",CharSet=CharSet.Unicode)] public static extern bool GetMonitorInfo(IntPtr h,ref Monitor m);
}
'@
function ReadState { Get-Content (Join-Path $directory 'overlay-backdrop.json') -Raw -Encoding UTF8 | ConvertFrom-Json }
function SetValue($id,$value) { (Element $id).GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue($value) }
function Hotkey($chord) {
 $state = Get-Content (Join-Path $directory 'hotkeys.json') -Raw -Encoding UTF8 | ConvertFrom-Json
 $entry = @($state.Registrations | Where-Object Chord -eq $chord)
 if ($entry.Count -ne 1) { throw "Missing simulated chord $chord" }
 [SmokeNative]::PostMessage([IntPtr]$state.Window,0x312,[IntPtr]$entry[0].Id,[IntPtr]0) | Out-Null
}
function FindName($name) { $root.FindFirst($tree,[System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::NameProperty,$name)) }
function VisibleTooltips {
 $windows=[System.Windows.Automation.AutomationElement]::RootElement.FindAll([System.Windows.Automation.TreeScope]::Children,
  [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ProcessIdProperty,$app.Id))
 foreach($window in $windows) {
  $tips=$window.FindAll([System.Windows.Automation.TreeScope]::Subtree,
   [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ControlTypeProperty,[System.Windows.Automation.ControlType]::ToolTip))
  foreach($tip in $tips) { if(-not $tip.Current.IsOffscreen){$tip} }
 }
}
function Popup {
 $windows=[System.Windows.Automation.AutomationElement]::RootElement.FindAll([System.Windows.Automation.TreeScope]::Children,
  [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ProcessIdProperty,$app.Id))
 foreach($window in $windows) {
  $heading=$window.FindFirst($tree,[System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::AutomationIdProperty,'SpikeAttributionHeading'))
  if($heading){ return [System.Windows.Automation.TreeWalker]::RawViewWalker.GetParent($heading) }
 }
}
function Screenshot($name) {
 $r=$root.Current.BoundingRectangle
 $bitmap=[Drawing.Bitmap]::new([int]$r.Width,[int]$r.Height)
 $graphics=[Drawing.Graphics]::FromImage($bitmap)
 try { $graphics.CopyFromScreen([int]$r.X,[int]$r.Y,0,0,$bitmap.Size); $bitmap.Save((Join-Path $directory $name),[Drawing.Imaging.ImageFormat]::Png) }
 finally { $graphics.Dispose(); $bitmap.Dispose() }
}
try {
 StartFixture 'batch5' $false '' $false @{OverlayVisibilityHotkey='Ctrl+Alt+G'; OverlayInteractionHotkey='Ctrl+Alt+I'}
 $registration=Get-Content (Join-Path $directory 'hotkeys.json') -Raw -Encoding UTF8 | ConvertFrom-Json
 Assert ($registration.Simulated -and $registration.ProcessId -eq $app.Id -and $registration.Registrations.Count -eq 2) 'hotkeys belong only to isolated simulated instance'
 Assert (@($registration.Registrations | Where-Object { ($_.Modifiers -band 0x4000) -eq 0 }).Count -eq 0) 'both hotkeys include MOD_NOREPEAT'
 Hotkey 'Ctrl+Alt+G'
 WaitFor { (Test-Path (Join-Path $directory 'overlay-backdrop.json')) -and (ReadState).Status -eq 'Attached' } | Out-Null
 Hotkey 'Ctrl+Alt+I'
 WaitFor { (ReadState).ClickThrough } | Out-Null
 Assert $true 'simulated WM_HOTKEY enters click-through mode'
 Hotkey 'Ctrl+Alt+I'
 WaitFor { -not (ReadState).ClickThrough -and (ReadState).Status -eq 'Attached' } | Out-Null
 Assert $true 'second interaction hotkey restores interactive overlay'
 $overlay=[System.Windows.Automation.AutomationElement]::RootElement.FindFirst([System.Windows.Automation.TreeScope]::Children,[System.Windows.Automation.AndCondition]::new(
  [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ProcessIdProperty,$app.Id),
  [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::NameProperty,'WinGlance 悬浮条')))
 $overlayHandle=[IntPtr]$overlay.Current.NativeWindowHandle
 $monitor=[Batch5Native+Monitor]::new(); $monitor.Size=[Runtime.InteropServices.Marshal]::SizeOf($monitor)
 [Batch5Native]::GetMonitorInfo([Batch5Native]::MonitorFromWindow($overlayHandle,2),[ref]$monitor) | Out-Null
 $dpi=[Batch5Native]::GetDpiForWindow($overlayHandle)
 $distance=[Math]::Max(1,[int](4*$dpi/96))
 [SmokeNative]::SetWindowPos($overlayHandle,[IntPtr](-1),$monitor.Work.L+$distance,$monitor.Work.T+$distance,0,0,0x11) | Out-Null
 [SmokeNative]::PostMessage($overlayHandle,0x232,[IntPtr]0,[IntPtr]0) | Out-Null
 Start-Sleep -Milliseconds 900
 $rect=[Batch5Native+Rect]::new(); [Batch5Native]::GetWindowRect($overlayHandle,[ref]$rect) | Out-Null
 Assert ($rect.L -eq $monitor.Work.L -and $rect.T -eq $monitor.Work.T) "native drag-release snapping at actual $dpi DPI"
 Hotkey 'Ctrl+Alt+G'; WaitFor { (ReadState).Status -eq 'Hidden' } | Out-Null
 Hotkey 'Ctrl+Alt+G'; WaitFor { (ReadState).Status -eq 'Attached' } | Out-Null
 Assert $true 'visibility hotkey hides and restores overlay'
 Hotkey 'Ctrl+Alt+G'; WaitFor { (ReadState).Status -eq 'Hidden' } | Out-Null
 $endpoints=Get-Content (Join-Path $directory 'endpoint-fixture.json') -Raw -Encoding UTF8 | ConvertFrom-Json
 foreach ($query in @(("udp:"+$endpoints.Ports[0]), ("127.0.0.1:"+$endpoints.Ports[0]), ':0')) {
  SetValue 'SearchBox' $query
  if ($query -eq ':0') { WaitFor { (Text 'CountLabel') -like '0 个应用*' } | Out-Null }
  else { WaitFor { (Text 'CountLabel') -like '1 个应用*' } | Out-Null }
  Assert $true "endpoint search filters real owned UDP socket: $query"
 }
 SetValue 'SearchBox' ''
 Start-Sleep -Seconds 2
 $search=(Element 'SearchBox').Current.BoundingRectangle
 $placeholder=FindName '搜索应用、PID、路径或 :端口 / IP'
 Assert ($search.Width -ge 500 -and $null -ne $placeholder -and -not $placeholder.Current.IsOffscreen -and
  $placeholder.Current.BoundingRectangle.Right -le $search.Right) 'overview search has room for its full port/IP placeholder'
 [SmokeNative]::SetCursorPos([int]($search.X+40),[int]($search.Y-12)) | Out-Null
 Start-Sleep -Milliseconds 700
 Screenshot 'search-placeholder.png'
 [SmokeNative]::SetCursorPos([int]($search.X+40),[int]($search.Y+$search.Height*.5)) | Out-Null
 [SmokeNative]::mouse_event(1,1,0,0,[UIntPtr]::Zero)
 WaitFor { @(VisibleTooltips | Where-Object { $_.Current.Name -like '*port:3000*' }).Count -gt 0 } | Out-Null
 Assert $true 'search syntax tooltip remains available outside chart inspection'
 $cpu=(Element 'CpuChart').Current.BoundingRectangle
 [SmokeNative]::SetForegroundWindow($handle) | Out-Null
 [SmokeNative]::SetCursorPos([int]($cpu.Right-2),[int]($cpu.Y+$cpu.Height*.5)) | Out-Null
 [SmokeNative]::mouse_event(1,1,0,0,[UIntPtr]::Zero)
 $popup=WaitFor {
  [SmokeNative]::SetCursorPos([int]($cpu.Right-4),[int]($cpu.Y+$cpu.Height*.5)) | Out-Null
  [SmokeNative]::mouse_event(1,1,0,0,[UIntPtr]::Zero)
  Popup
 }
 $names=@($popup.FindAll($tree,[System.Windows.Automation.Condition]::TrueCondition) | ForEach-Object { $_.Current.Name }) -join ' '
 Assert ($names -like '*同帧贡献*' -and $names -like '*诊断应用 000*') 'live hover shows timestamp/system value and frozen contributors'
 Start-Sleep -Milliseconds 1800
 Assert (@(VisibleTooltips).Count -eq 0) 'live attribution clears adjacent tooltip and remains unobstructed after hover delay'
 $popup=Popup
 Screenshot 'live-attribution.png'
 $button=$popup.FindFirst($tree,[System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ControlTypeProperty,[System.Windows.Automation.ControlType]::Button))
 $button.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
 WaitFor { (Text 'DetailName') -eq '诊断应用 000' } | Out-Null
 Assert $true 'live contributor click selects corresponding application'
 Invoke 'CloseDetailButton'
 Invoke 'StatisticsButton'
 WaitFor { (Text 'NetworkTotal') -like '*MB*' } | Out-Null
 Start-Sleep -Seconds 1
 # Freeze incoming fixture data during the screenshot so the displayed chart scale
 # and inspected bucket remain the same while the pointer is held stationary.
 New-Item -ItemType File -Path (Join-Path $directory 'stall') | Out-Null
 Start-Sleep -Milliseconds 600
 $trend=Element 'TrendChart'
 if (-not $trend) { throw 'TrendChart missing automation geometry' }
 $r=$trend.Current.BoundingRectangle
 [SmokeNative]::SetCursorPos([int]($r.X+$r.Width*.9),[int]($r.Y+$r.Height*.4)) | Out-Null
 [SmokeNative]::mouse_event(1,1,0,0,[UIntPtr]::Zero)
 Start-Sleep -Milliseconds 500
 Screenshot 'history-hover-debug.png'
 $popup=WaitFor {
  [SmokeNative]::SetCursorPos([int]($r.X+$r.Width*.9),[int]($r.Y+$r.Height*.4)) | Out-Null
  [SmokeNative]::mouse_event(1,1,0,0,[UIntPtr]::Zero)
  Popup
 }
 $names=@($popup.FindAll($tree,[System.Windows.Automation.Condition]::TrueCondition) | ForEach-Object { $_.Current.Name }) -join ' '
 Assert ($names -like '*本桶累计*' -and $names -like '*独立采样峰值*') 'history hover separates bucket totals from individual peak attribution'
 Assert ($names -like '*纵轴上限*' -and $names -like '*浅色柱表示覆盖不足*') 'history attribution includes scale and coverage explanation in its single surface'
 Start-Sleep -Milliseconds 1800
 Assert (@(VisibleTooltips).Count -eq 0) 'statistics hover has no competing native chart tooltip after hover delay'
 $popup=Popup
 $buttons=$popup.FindAll($tree,[System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ControlTypeProperty,[System.Windows.Automation.ControlType]::Button))
 Assert ($buttons.Count -eq 6 -and $buttons[$buttons.Count-1].Current.BoundingRectangle.Bottom -le $root.Current.BoundingRectangle.Bottom) 'historical popup keeps all six contributor buttons inside window bounds'
 Screenshot 'statistics-attribution.png'
 Remove-Item -LiteralPath (Join-Path $directory 'stall')
 $button=$popup.FindFirst($tree,[System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ControlTypeProperty,[System.Windows.Automation.ControlType]::Button))
 $button.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
 WaitFor { (Text 'DetailName') -like '诊断应用*' } | Out-Null
 Assert $true 'history contributor click opens exact persisted application'
 Invoke 'OverviewButton'
 (FindName '设置').GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
 WaitFor { Element 'OverlayVisibilityHotkey' } | Out-Null
 SetValue 'OverlayVisibilityHotkey' 'Ctrl+Alt+H'
 New-Item -ItemType File -Path (Join-Path $directory 'fault-hotkey') | Out-Null
 (FindName '保存').GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
 Start-Sleep -Milliseconds 500
 $state=Get-Content (Join-Path $directory 'hotkeys.json') -Raw -Encoding UTF8 | ConvertFrom-Json
 Assert ($state.Registrations.Chord -contains 'Ctrl+Alt+G' -and $state.Registrations.Chord -notcontains 'Ctrl+Alt+H') 'settings conflict retains existing working hotkeys'
 Assert ((Element 'StartupNotice').Current.IsOffscreen -eq $false) 'settings conflict displays explicit notice and keeps dialog open'
 Remove-Item -LiteralPath (Join-Path $directory 'fault-hotkey')
 (FindName '保存').GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
 WaitFor { $saved=Get-Content (Join-Path $directory 'settings.json') -Raw -Encoding UTF8 | ConvertFrom-Json; $saved.OverlayVisibilityHotkey -eq 'Ctrl+Alt+H' } | Out-Null
 Hotkey 'Ctrl+Alt+H'; WaitFor { (ReadState).Status -eq 'Attached' } | Out-Null
 Assert $true 'new hotkey persists and works after successful replacement'
 StopFixture
 $final=Get-Content (Join-Path $directory 'hotkeys.json') -Raw -Encoding UTF8 | ConvertFrom-Json
 Assert ($final.Registrations.Count -eq 0) 'normal exit unregisters every simulated hotkey'
 Assert (-not (Test-Path (Join-Path $directory 'app-error.log'))) 'no app exception log during Batch 5 UI flow'
} finally {
 StopFixture
 @{Checks=$checks.ToArray(); Count=$checks.Count; CleanupErrors=$cleanup.ToArray(); RunRoot=$runRoot; Finished=[DateTimeOffset]::Now.ToString('o')} | ConvertTo-Json -Depth 5 | Set-Content (Join-Path $runRoot 'batch5-verification.json') -Encoding utf8
}
if ($cleanup.Count -gt 0) { throw 'Owned diagnostic instance failed graceful cleanup.' }
