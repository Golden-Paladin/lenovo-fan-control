<#
  Legion Fan Control - simple fan curve editor for Lenovo Legion 5 Pro 16ARH7H (Gen 7, AMD)
  Uses Lenovo's BIOS WMI interface (root\WMI: LENOVO_FAN_METHOD / LENOVO_GAMEZONE_DATA),
  the same interface Lenovo Vantage / Legion Toolkit use. Requires Administrator.

  Usage:
    FanControl.ps1            -> opens the GUI
    FanControl.ps1 -Apply     -> headless: applies saved curve.json (e.g. from a logon task)
#>
param([switch]$Apply, [switch]$Diag)

$ErrorActionPreference = 'Stop'
$NS        = 'root\WMI'
$CurveFile = Join-Path $PSScriptRoot 'curve.json'
$Points    = 10   # BIOS fan table always has 10 points

# Smart fan mode values (GetSmartFanMode / SetSmartFanMode)
$Modes = [ordered]@{ 'Quiet' = 1; 'Balanced' = 2; 'Performance' = 3; 'Custom' = 255 }

# ---------------------------------------------------------------- WMI helpers
$script:cache = @{}
function Get-Wmi($class) {
    if (-not $script:cache[$class]) {
        $script:cache[$class] = Get-CimInstance -Namespace $NS -ClassName $class | Select-Object -First 1
    }
    $script:cache[$class]
}
function Call($class, $method, $arguments = @{}) {
    Invoke-CimMethod -InputObject (Get-Wmi $class) -MethodName $method -Arguments $arguments
}
function Get-GZ($method) { [int](Call 'LENOVO_GAMEZONE_DATA' $method).Data }

function Try-Get([scriptblock]$sb) { try { & $sb } catch { $null } }

# Alternate sensor API on LENOVO_FAN_METHOD (GameZone temp/fan getters return 0 / fail on this BIOS)
function Get-SensorTemp([byte]$id) { [int](Call 'LENOVO_FAN_METHOD' 'Fan_GetCurrentSensorTemperature' @{ SensorID = $id }).CurrentSensorTemperature }
function Get-FanRpm([byte]$id)     { [int](Call 'LENOVO_FAN_METHOD' 'Fan_GetCurrentFanSpeed' @{ FanID = $id }).CurrentFanSpeed }
function First-NonZero([scriptblock[]]$getters) {
    foreach ($g in $getters) { $v = Try-Get $g; if ($v) { return $v } }
    $null
}

function Get-Status {
    [pscustomobject]@{
        # Confirmed on 16ARH7H: sensor 3 = CPU, sensor 4 = GPU, fan 0 = CPU fan, fan 1 = GPU fan
        CpuTemp = First-NonZero @({ Get-SensorTemp 3 }, { Get-GZ 'GetCPUTemp' })
        GpuTemp = First-NonZero @({ Get-SensorTemp 4 }, { Get-GZ 'GetGPUTemp' })
        Fan1    = Try-Get { Get-FanRpm 0 }
        Fan2    = Try-Get { Get-FanRpm 1 }
        Mode    = Try-Get { Get-GZ 'GetSmartFanMode' }
        Full    = Try-Get { [bool](Call 'LENOVO_FAN_METHOD' 'Fan_Get_FullSpeed').Status }
    }
}

function Test-Admin {
    ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

# Fan speed steps (RPM) and temperature points defined by the BIOS.
# Falls back to generic values if the BIOS table can't be read.
function Get-FanTableInfo {
    try { $info = Get-FanTableInfoRaw } catch { $info = $null }
    if (-not $info -or $info.CpuRpm.Length -lt 2) {
        $info = [pscustomobject]@{ CpuRpm = [int[]](0..9 | ForEach-Object { $_ * 500 }); GpuRpm = [int[]](0..9 | ForEach-Object { $_ * 500 }); CpuTemps = @(); GpuTemps = @(); Fallback = $true }
    }
    $info
}

function Get-FanTableInfoRaw {
    $rows = Get-CimInstance -Namespace $NS -ClassName LENOVO_FAN_TABLE_DATA
    $pick = { param($f, $s) $rows | Where-Object { $_.Fan_Id -eq $f -and $_.Sensor_ID -eq $s } | Select-Object -First 1 }
    $cpu = & $pick 0 3; $gpu = & $pick 1 4
    if (-not $cpu) { $cpu = $rows | Where-Object Fan_Id -eq 0 | Select-Object -First 1 }
    if (-not $gpu) { $gpu = $rows | Where-Object Fan_Id -eq 1 | Select-Object -First 1 }
    [pscustomobject]@{
        CpuRpm   = [int[]]$cpu.FanTable_Data
        GpuRpm   = [int[]]$gpu.FanTable_Data
        CpuTemps = [int[]]$cpu.SensorTable_Data
        GpuTemps = [int[]]$gpu.SensorTable_Data
        Fallback = $false
    }
}

# 64-byte table: FSTM(u8)=1, FSID(u8)=0, FSTL(u32)=0, then 10 x u16 levels, zero padded
function ConvertTo-FanTableBytes([int[]]$levels) {
    $b = New-Object byte[] 64
    $b[0] = 1
    for ($i = 0; $i -lt $Points; $i++) {
        $v = [uint16]$levels[$i]
        $b[6 + 2 * $i] = $v -band 0xFF
        $b[7 + 2 * $i] = ($v -shr 8) -band 0xFF
    }
    , $b
}

function Read-CurrentCurve([int]$maxLevel) {
    foreach ($pair in @(@(0, 3), @(0, 0), @(1, 4))) {
        try {
            $r = Call 'LENOVO_FAN_METHOD' 'Fan_Get_Table' @{ FanID = [byte]$pair[0]; SensorID = [byte]$pair[1] }
            if ($null -eq $r.FanTable) { continue }
            $b = [byte[]]$r.FanTable
            if ($b.Length -ge 26) {
                $lv = [int[]](0..($Points - 1) | ForEach-Object { [int]$b[6 + 2 * $_] + 256 * [int]$b[7 + 2 * $_] })
                if (($lv | Measure-Object -Maximum).Maximum -le $maxLevel -and ($lv | Measure-Object -Sum).Sum -gt 0) { return , $lv }
            }
        } catch {}
    }
    $null
}

function Set-FanCurve([int[]]$levels) {
    # Fan table only takes effect in Custom mode
    if ((Get-GZ 'GetSmartFanMode') -ne 255) {
        Call 'LENOVO_GAMEZONE_DATA' 'SetSmartFanMode' @{ Data = [uint32]255 } | Out-Null
        Start-Sleep -Milliseconds 500
    }
    Call 'LENOVO_FAN_METHOD' 'Fan_Set_FullSpeed' @{ Status = $false } | Out-Null
    Call 'LENOVO_FAN_METHOD' 'Fan_Set_Table' @{ FanTable = (ConvertTo-FanTableBytes $levels) } | Out-Null
}

function Fix-Curve([int[]]$lv, [int]$maxLevel) {
    # Clamp, force non-decreasing, and lock the last (hottest) point to max as a safety net
    # Levels are 1-based: level N = Nth RPM step of the BIOS table
    for ($i = 0; $i -lt $lv.Length; $i++) { $lv[$i] = [Math]::Max(1, [Math]::Min($maxLevel, $lv[$i])) }
    for ($i = 1; $i -lt $lv.Length; $i++) { if ($lv[$i] -lt $lv[$i - 1]) { $lv[$i] = $lv[$i - 1] } }
    $lv[$lv.Length - 1] = $maxLevel
    , $lv
}

# ---------------------------------------------------------------- diagnostics
if ($Diag) {
    "Admin: $(Test-Admin)"
    $tests = [ordered]@{
        'GAMEZONE instance'  = { Get-Wmi 'LENOVO_GAMEZONE_DATA' | Out-Null; 'ok' }
        'FAN_METHOD instance'= { Get-Wmi 'LENOVO_FAN_METHOD' | Out-Null; 'ok' }
        'GetCPUTemp'         = { Get-GZ 'GetCPUTemp' }
        'GetGPUTemp'         = { Get-GZ 'GetGPUTemp' }
        'GetFan1Speed'       = { Get-GZ 'GetFan1Speed' }
        'GetFan2Speed'       = { Get-GZ 'GetFan2Speed' }
        'GetSmartFanMode'    = { Get-GZ 'GetSmartFanMode' }
        'Fan_Get_FullSpeed'  = { (Call 'LENOVO_FAN_METHOD' 'Fan_Get_FullSpeed').Status }
        'FAN_TABLE_DATA'     = { (Get-CimInstance -Namespace $NS -ClassName LENOVO_FAN_TABLE_DATA | ForEach-Object { "`n   fan=$($_.Fan_Id) sensor=$($_.Sensor_ID) rpm=[$($_.FanTable_Data -join ',')] temps=[$($_.SensorTable_Data -join ',')] min=$($_.CurrentFanMinSpeed) max=$($_.CurrentFanMaxSpeed)" }) -join '' }
    }
    foreach ($id in 0..4) {
        $tests["SensorTemp($id)"] = [scriptblock]::Create("Get-SensorTemp $id")
        $tests["FanRpm($id)"]     = [scriptblock]::Create("Get-FanRpm $id")
    }
    foreach ($f in 0..1) { foreach ($s in 0..4) {
        $tests["Fan_Get_Table($f,$s)"] = [scriptblock]::Create(@"
`$r = Call 'LENOVO_FAN_METHOD' 'Fan_Get_Table' @{ FanID = [byte]$f; SensorID = [byte]$s }
if (`$null -eq `$r.FanTable) { "empty (size=`$(`$r.FanTableSize))" } else { ([byte[]]`$r.FanTable | Select-Object -First 26) -join ',' }
"@)
    } }
    foreach ($k in $tests.Keys) {
        try { "{0,-22} {1}" -f $k, ((& $tests[$k]) -join ' ') } catch { "{0,-22} FAILED: {1}" -f $k, $_.Exception.Message }
    }
    return
}

# ---------------------------------------------------------------- headless mode
if ($Apply) {
    if (-not (Test-Path $CurveFile)) { throw "No saved curve at $CurveFile" }
    $info = Get-FanTableInfo
    $max = [Math]::Max(1, $info.CpuRpm.Length)
    $lv = Fix-Curve ([int[]](Get-Content $CurveFile -Raw | ConvertFrom-Json)) $max
    Set-FanCurve $lv
    "Applied curve: $($lv -join ', ')"
    return
}

# ---------------------------------------------------------------- GUI
Add-Type -AssemblyName System.Windows.Forms, System.Drawing
[System.Windows.Forms.Application]::EnableVisualStyles()

if (-not (Test-Admin)) {
    [System.Windows.Forms.MessageBox]::Show("This needs to run as Administrator.`nUse Run-FanControl.bat.", 'Legion Fan Control', 'OK', 'Error') | Out-Null
    return
}
try { Get-Wmi 'LENOVO_FAN_METHOD' | Out-Null; Get-Wmi 'LENOVO_GAMEZONE_DATA' | Out-Null }
catch {
    [System.Windows.Forms.MessageBox]::Show("Could not open the Lenovo WMI interface:`n`n$($_.Exception.Message)`n`nTry: FanControl.ps1 -Diag", 'Legion Fan Control', 'OK', 'Error') | Out-Null
    return
}
$info = Get-FanTableInfo
$maxLevel = [Math]::Max(2, $info.CpuRpm.Length)
$deg = [char]0xB0

$presets = [ordered]@{
    'Silent'     = @(1, 1, 1, 2, 3, 4, 5, 7, 9, $maxLevel)
    'Default'    = @(1, 2, 3, 4, 5, 6, 7, 8, 9, $maxLevel)
    'Aggressive' = @(2, 3, 4, 6, 7, 8, 9, $maxLevel, $maxLevel, $maxLevel)
}

$form = New-Object System.Windows.Forms.Form -Property @{
    Text = 'Legion Fan Control'; Size = '760,520'; StartPosition = 'CenterScreen'
    FormBorderStyle = 'FixedSingle'; MaximizeBox = $false; Font = New-Object System.Drawing.Font('Segoe UI', 9)
}

$iconPath = Join-Path $PSScriptRoot 'fan.ico'
if (Test-Path $iconPath) { try { $form.Icon = New-Object System.Drawing.Icon($iconPath) } catch {} }

# Status line
$status = New-Object System.Windows.Forms.Label -Property @{ Location = '12,10'; Size = '720,40'; Font = New-Object System.Drawing.Font('Segoe UI', 11, [System.Drawing.FontStyle]::Bold) }
$form.Controls.Add($status)

# Curve editor
$grp = New-Object System.Windows.Forms.GroupBox -Property @{ Text = 'Fan curve - drag the points up/down (or click anywhere in a column)'; Location = '12,55'; Size = '720,300' }
$form.Controls.Add($grp)
$graph = New-Object System.Windows.Forms.Panel -Property @{ Location = '10,20'; Size = '700,272'; BackColor = 'White'; Cursor = 'Hand' }
[System.Windows.Forms.Panel].GetProperty('DoubleBuffered', [Reflection.BindingFlags]'NonPublic,Instance').SetValue($graph, $true, $null)
$grp.Controls.Add($graph)

# Graph geometry / state
$Geo = @{ L = 52; R = 12; T = 30; B = 44 }
$script:levels = [int[]](@(1) * $Points)
$script:drag = -1; $script:hover = -1
$script:cpuPt = -1; $script:gpuPt = -1; $script:cpuNow = $null; $script:gpuNow = $null

function Get-ColW   { ($graph.Width - $Geo.L - $Geo.R) / $Points }
function Get-PlotH  { $graph.Height - $Geo.T - $Geo.B }
function Get-PtX([int]$i) { [float]($Geo.L + ($i + 0.5) * (Get-ColW)) }
function Get-PtY([int]$l) { [float]($Geo.T + ($maxLevel - $l) / ($maxLevel - 1) * (Get-PlotH)) }
function Get-ColAt($x)   { [int][Math]::Max(0, [Math]::Min($Points - 1, [Math]::Floor(($x - $Geo.L) / (Get-ColW)))) }
function Get-LevelAt($y) { [int][Math]::Max(1, [Math]::Min($maxLevel, [Math]::Round($maxLevel - ($y - $Geo.T) / (Get-PlotH) * ($maxLevel - 1)))) }
function Get-Rpm($arr, $l) { if ($l -ge 1 -and $l -le $arr.Length) { $arr[$l - 1] } else { '?' } }
function Get-SensorPoint($t, $temps) {
    if ($null -eq $t -or $temps.Length -eq 0) { return -1 }
    $idx = 0
    for ($i = 0; $i -lt [Math]::Min($Points, $temps.Length); $i++) { if ($t -ge $temps[$i]) { $idx = $i } }
    $idx
}

function Set-Point([int]$i, [int]$v) {
    if ($i -eq $Points - 1) { return }   # hottest point locked to max
    $lv = $script:levels
    if ($lv[$i] -eq $v) { return }
    $lv[$i] = $v
    # keep curve monotonic: push neighbours along
    for ($j = $i + 1; $j -lt $Points; $j++) { if ($lv[$j] -lt $v) { $lv[$j] = $v } }
    for ($j = $i - 1; $j -ge 0; $j--)     { if ($lv[$j] -gt $v) { $lv[$j] = $v } }
    $lv[$Points - 1] = $maxLevel
    $graph.Invalidate()
}
function Get-BarLevels { , ([int[]]$script:levels.Clone()) }
function Set-BarLevels([int[]]$lv) { $script:levels = [int[]](Fix-Curve ([int[]]$lv.Clone()) $maxLevel); $graph.Invalidate() }

# Drawing resources
$Col = @{
    Grid = [System.Drawing.Color]::FromArgb(234, 234, 240); Text = [System.Drawing.Color]::FromArgb(110, 110, 120)
    Line = [System.Drawing.Color]::FromArgb(124, 58, 237);  Fill = [System.Drawing.Color]::FromArgb(36, 124, 58, 237)
    Cpu  = [System.Drawing.Color]::FromArgb(37, 99, 235);   Gpu  = [System.Drawing.Color]::FromArgb(22, 163, 74)
    Hover = [System.Drawing.Color]::FromArgb(246, 243, 255); Lock = [System.Drawing.Color]::FromArgb(150, 150, 160)
}
$fSm = New-Object System.Drawing.Font('Segoe UI', 8)
$fSmB = New-Object System.Drawing.Font('Segoe UI', 8, [System.Drawing.FontStyle]::Bold)
$fHint = New-Object System.Drawing.Font('Segoe UI', 9, [System.Drawing.FontStyle]::Bold)
$fmtC = New-Object System.Drawing.StringFormat -Property @{ Alignment = 'Center' }
$fmtR = New-Object System.Drawing.StringFormat -Property @{ Alignment = 'Far'; LineAlignment = 'Center' }

$graph.Add_Paint({
    param($s, $e)
    $g = $e.Graphics
    $g.SmoothingMode = 'AntiAlias'; $g.TextRenderingHint = 'ClearTypeGridFit'
    $cw = Get-ColW; $plotB = $Geo.T + (Get-PlotH)

    # column backgrounds: hovered column, and where each fan is right now
    if ($script:hover -ge 0 -or $script:drag -ge 0) {
        $hc = if ($script:drag -ge 0) { $script:drag } else { $script:hover }
        $b = New-Object System.Drawing.SolidBrush($Col.Hover); $g.FillRectangle($b, [float]($Geo.L + $hc * $cw), [float]$Geo.T, [float]$cw, [float](Get-PlotH)); $b.Dispose()
    }
    foreach ($pair in @(@($script:cpuPt, $Col.Cpu, 0), @($script:gpuPt, $Col.Gpu, 1))) {
        if ($pair[0] -lt 0) { continue }
        $b = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(22, $pair[1]))
        $half = [float]($cw / 2)
        $g.FillRectangle($b, [float]($Geo.L + $pair[0] * $cw + $pair[2] * $half), [float]$Geo.T, $half, [float](Get-PlotH)); $b.Dispose()
    }

    # horizontal grid, one line per speed step, labelled with rpm
    $pg = New-Object System.Drawing.Pen($Col.Grid); $tb = New-Object System.Drawing.SolidBrush($Col.Text)
    for ($l = 1; $l -le $maxLevel; $l++) {
        $y = Get-PtY $l
        $g.DrawLine($pg, [float]$Geo.L, $y, [float]($graph.Width - $Geo.R), $y)
        $g.DrawString("$(Get-Rpm $info.CpuRpm $l)", $fSm, $tb, (New-Object System.Drawing.RectangleF(0, ($y - 8), ($Geo.L - 6), 16)), $fmtR)
    }
    $g.DrawString('rpm', $fSm, $tb, 8, 4)
    $pg.Dispose()

    # curve area + line
    $pts = for ($i = 0; $i -lt $Points; $i++) { New-Object System.Drawing.PointF((Get-PtX $i), (Get-PtY $script:levels[$i])) }
    $poly = @(New-Object System.Drawing.PointF((Get-PtX 0), [float]$plotB)) + $pts + @(New-Object System.Drawing.PointF((Get-PtX ($Points - 1)), [float]$plotB))
    $fb = New-Object System.Drawing.SolidBrush($Col.Fill); $g.FillPolygon($fb, [System.Drawing.PointF[]]$poly); $fb.Dispose()
    $pl = New-Object System.Drawing.Pen($Col.Line, 2.5); $g.DrawLines($pl, [System.Drawing.PointF[]]$pts); $pl.Dispose()

    # points
    $white = New-Object System.Drawing.Pen([System.Drawing.Color]::White, 2)
    for ($i = 0; $i -lt $Points; $i++) {
        $p = $pts[$i]; $locked = ($i -eq $Points - 1)
        $r = if ($i -eq $script:drag -or ($script:drag -lt 0 -and $i -eq $script:hover)) { 9 } else { 6.5 }
        $pb = New-Object System.Drawing.SolidBrush($(if ($locked) { $Col.Lock } else { $Col.Line }))
        $g.FillEllipse($pb, $p.X - $r, $p.Y - $r, 2 * $r, 2 * $r); $g.DrawEllipse($white, $p.X - $r, $p.Y - $r, 2 * $r, 2 * $r); $pb.Dispose()
        $lbl = if ($locked) { 'max' } else { "$($script:levels[$i])" }
        $g.DrawString($lbl, $fSmB, $tb, (New-Object System.Drawing.RectangleF(($p.X - 20), ($p.Y - $r - 16), 40, 14)), $fmtC)
    }
    $white.Dispose()

    # x axis: CPU temp row and GPU temp row, active point in bold
    $cb = New-Object System.Drawing.SolidBrush($Col.Cpu); $gb = New-Object System.Drawing.SolidBrush($Col.Gpu)
    $g.DrawString('CPU', $fSmB, $cb, 8, [float]($plotB + 6)); $g.DrawString('GPU', $fSmB, $gb, 8, [float]($plotB + 23))
    for ($i = 0; $i -lt $Points; $i++) {
        $x = Get-PtX $i
        if ($i -lt $info.CpuTemps.Length) { $g.DrawString("$($info.CpuTemps[$i])$deg", $(if ($i -eq $script:cpuPt) { $fSmB } else { $fSm }), $cb, (New-Object System.Drawing.RectangleF(($x - 25), ($plotB + 6), 50, 16)), $fmtC) }
        if ($i -lt $info.GpuTemps.Length) { $g.DrawString("$($info.GpuTemps[$i])$deg", $(if ($i -eq $script:gpuPt) { $fSmB } else { $fSm }), $gb, (New-Object System.Drawing.RectangleF(($x - 25), ($plotB + 23), 50, 16)), $fmtC) }
    }

    # hint line at top
    $hc = if ($script:drag -ge 0) { $script:drag } else { $script:hover }
    if ($hc -ge 0) {
        $l = $script:levels[$hc]
        $ct = if ($hc -lt $info.CpuTemps.Length) { $info.CpuTemps[$hc] } else { '?' }
        $gt = if ($hc -lt $info.GpuTemps.Length) { $info.GpuTemps[$hc] } else { '?' }
        $txt = "Point $($hc + 1):  CPU fan $(Get-Rpm $info.CpuRpm $l) rpm at $ct$deg   |   GPU fan $(Get-Rpm $info.GpuRpm $l) rpm at $gt$deg"
        if ($hc -eq $Points - 1) { $txt += '   (locked)' }
        $lb = New-Object System.Drawing.SolidBrush($Col.Line); $g.DrawString($txt, $fHint, $lb, [float]$Geo.L, 6); $lb.Dispose()
    } else {
        $live = @()
        if ($null -ne $script:cpuNow) { $live += "CPU $($script:cpuNow)$deg -> point $($script:cpuPt + 1)" }
        if ($null -ne $script:gpuNow) { $live += "GPU $($script:gpuNow)$deg -> point $($script:gpuPt + 1)" }
        $g.DrawString(($live -join '     '), $fSm, $tb, [float]$Geo.L, 8)
    }
    $cb.Dispose(); $gb.Dispose(); $tb.Dispose()
})

$graph.Add_MouseDown({ param($s, $e) if ($e.Button -ne 'Left') { return }; $c = Get-ColAt $e.X; $script:drag = $c; Set-Point $c (Get-LevelAt $e.Y); $graph.Invalidate() })
$graph.Add_MouseMove({
    param($s, $e)
    if ($script:drag -ge 0) { Set-Point $script:drag (Get-LevelAt $e.Y); return }
    $c = Get-ColAt $e.X
    if ($c -ne $script:hover) { $script:hover = $c; $graph.Invalidate() }
})
$graph.Add_MouseUp({ $script:drag = -1; $graph.Invalidate() })
$graph.Add_MouseLeave({ if ($script:drag -lt 0) { $script:hover = -1; $graph.Invalidate() } })

# Buttons
function New-Btn($text, $loc, $w = 110) {
    $b = New-Object System.Windows.Forms.Button -Property @{ Text = $text; Location = $loc; Size = "$w,30" }
    $form.Controls.Add($b); $b
}
function Try-Do([scriptblock]$sb) {
    try { & $sb } catch { [System.Windows.Forms.MessageBox]::Show($_.Exception.Message, 'Error', 'OK', 'Error') | Out-Null }
}

$lblP = New-Object System.Windows.Forms.Label -Property @{ Text = 'Presets:'; Location = '12,371'; AutoSize = $true }
$form.Controls.Add($lblP)
$px = 70
foreach ($name in $presets.Keys) {
    $b = New-Btn $name "$px,365" 95
    $b.Tag = $name
    $b.Add_Click({ param($s) Set-BarLevels ([int[]]$presets[$s.Tag]) })
    $px += 100
}

$btnApply = New-Btn 'Apply curve' '480,365' 120
$btnApply.Font = New-Object System.Drawing.Font('Segoe UI', 9, [System.Drawing.FontStyle]::Bold)
$script:appliedCurve = $null
$btnApply.Add_Click({ Try-Do { $lv = Get-BarLevels; Set-FanCurve $lv; $script:appliedCurve = $lv; $script:lastApply = Get-Date; & $refresh } })

$btnSave = New-Btn 'Save' '610,365' 120
$btnSave.Add_Click({ Try-Do { (Get-BarLevels) | ConvertTo-Json -Compress | Set-Content $CurveFile; [System.Windows.Forms.MessageBox]::Show("Saved to $CurveFile") | Out-Null } })

$lblM = New-Object System.Windows.Forms.Label -Property @{ Text = 'Mode:'; Location = '12,416'; AutoSize = $true }
$form.Controls.Add($lblM)
$mx = 70
foreach ($m in 'Quiet', 'Balanced', 'Performance') {
    $b = New-Btn $m "$mx,410" 95
    $b.Tag = $Modes[$m]
    # Picking a BIOS mode turns off auto re-apply so it doesn't flip back to Custom
    $b.Add_Click({ param($s) Try-Do { $chkReapply.Checked = $false; Call 'LENOVO_GAMEZONE_DATA' 'SetSmartFanMode' @{ Data = [uint32]$s.Tag } | Out-Null; & $refresh } })
    $mx += 100
}
$btnFull = New-Btn 'Toggle max fans' '480,410' 120
$btnFull.Add_Click({ Try-Do { $cur = [bool](Call 'LENOVO_FAN_METHOD' 'Fan_Get_FullSpeed').Status; Call 'LENOVO_FAN_METHOD' 'Fan_Set_FullSpeed' @{ Status = (-not $cur) } | Out-Null } })

# Timing controls
$SettingsFile = Join-Path $PSScriptRoot 'settings.json'
$settings = [pscustomobject]@{ RefreshSec = 2.0; ReapplyOn = $false; ReapplySec = 60 }
if (Test-Path $SettingsFile) {
    try { $loaded = Get-Content $SettingsFile -Raw | ConvertFrom-Json; foreach ($p in 'RefreshSec', 'ReapplyOn', 'ReapplySec') { if ($null -ne $loaded.$p) { $settings.$p = $loaded.$p } } } catch {}
}
function Save-Settings { try { $settings | ConvertTo-Json | Set-Content $SettingsFile } catch {} }

$lblR = New-Object System.Windows.Forms.Label -Property @{ Text = 'Update readings every'; Location = '12,459'; AutoSize = $true }
$numRefresh = New-Object System.Windows.Forms.NumericUpDown -Property @{
    Location = '150,456'; Size = '60,24'; DecimalPlaces = 1; Increment = 0.5; Minimum = 0.5; Maximum = 60
    Value = [decimal][Math]::Min(60, [Math]::Max(0.5, [double]$settings.RefreshSec))
}
$lblR2 = New-Object System.Windows.Forms.Label -Property @{ Text = 'sec'; Location = '214,459'; AutoSize = $true }

$chkReapply = New-Object System.Windows.Forms.CheckBox -Property @{ Text = 'Re-apply curve every'; Location = '290,457'; AutoSize = $true; Checked = [bool]$settings.ReapplyOn }
$numReapply = New-Object System.Windows.Forms.NumericUpDown -Property @{
    Location = '435,456'; Size = '60,24'; Minimum = 5; Maximum = 3600; Increment = 5
    Value = [decimal][Math]::Min(3600, [Math]::Max(5, [int]$settings.ReapplySec))
}
$lblR3 = New-Object System.Windows.Forms.Label -Property @{ Text = 'sec  (keeps your curve active if Vantage/BIOS resets it)'; Location = '499,459'; AutoSize = $true; ForeColor = 'Gray' }
$form.Controls.AddRange(@($lblR, $numRefresh, $lblR2, $chkReapply, $numReapply, $lblR3))

$note = New-Object System.Windows.Forms.Label -Property @{
    Text = 'Apply switches to Custom mode (purple). Fn+Q or a mode button reverts to BIOS curves. Hottest point is locked to max for safety. Blue/green shading = where the CPU/GPU fan is right now.'
    Location = '12,490'; Size = '720,32'; ForeColor = 'Gray'
}
$form.Controls.Add($note)
$form.Size = '760,570'

# Initial curve: saved file > current BIOS table > default preset
$init = $null
if (Test-Path $CurveFile) { try { $init = [int[]](Get-Content $CurveFile -Raw | ConvertFrom-Json) } catch {} }
if (-not $init) { $init = Read-CurrentCurve $maxLevel }
if (-not $init) { $init = [int[]]$presets['Default'] }
Set-BarLevels $init

# Live status refresh
$modeNames = @{}; foreach ($k in $Modes.Keys) { $modeNames[[int]$Modes[$k]] = $k }
$script:lastApply = $null
$refresh = {
    try {
        $s = Get-Status
        $mn = if ($null -ne $s.Mode -and $modeNames.ContainsKey([int]$s.Mode)) { $modeNames[[int]$s.Mode] } else { "?($($s.Mode))" }
        $full = if ($s.Full) { '   [MAX FANS]' } else { '' }
        $applied = if ($script:lastApply) { "   last applied $($script:lastApply.ToString('HH:mm:ss'))" } else { '' }
        $status.Text = "CPU $($s.CpuTemp)$deg`C    GPU $($s.GpuTemp)$deg`C    Fan1 $($s.Fan1) rpm    Fan2 $($s.Fan2) rpm`nMode: $mn$full$applied    (updated $((Get-Date).ToString('HH:mm:ss')))"
        $status.ForeColor = if ($s.Mode -eq 255) { 'Purple' } else { 'Black' }

        # Each fan follows its own sensor: CPU fan <- CPU temp, GPU fan <- GPU temp
        $script:cpuNow = $s.CpuTemp; $script:gpuNow = $s.GpuTemp
        $script:cpuPt = Get-SensorPoint $s.CpuTemp $info.CpuTemps
        $script:gpuPt = Get-SensorPoint $s.GpuTemp $info.GpuTemps
        $graph.Invalidate()
    } catch { $status.Text = "Status read failed: $($_.Exception.Message)" }
}

$timer = New-Object System.Windows.Forms.Timer
$timer.Interval = [int]([double]$numRefresh.Value * 1000)
$timer.Add_Tick($refresh)
$numRefresh.Add_ValueChanged({
    $timer.Interval = [int]([double]$numRefresh.Value * 1000)
    $settings.RefreshSec = [double]$numRefresh.Value; Save-Settings
})

$reapplyTimer = New-Object System.Windows.Forms.Timer
$reapplyTimer.Interval = [int]$numReapply.Value * 1000
$reapplyTimer.Add_Tick({
    if (-not $chkReapply.Checked) { return }
    # Use the last applied curve, or the saved one if nothing applied this session
    $lv = $script:appliedCurve
    if (-not $lv -and (Test-Path $CurveFile)) { try { $lv = Fix-Curve ([int[]](Get-Content $CurveFile -Raw | ConvertFrom-Json)) $maxLevel } catch {} }
    if (-not $lv) { return }
    try { Set-FanCurve $lv; $script:appliedCurve = $lv; $script:lastApply = Get-Date } catch { $status.Text = "Re-apply failed: $($_.Exception.Message)" }
})
$numReapply.Add_ValueChanged({
    $reapplyTimer.Interval = [int]$numReapply.Value * 1000
    $settings.ReapplySec = [int]$numReapply.Value; Save-Settings
})
$chkReapply.Add_CheckedChanged({ $settings.ReapplyOn = $chkReapply.Checked; Save-Settings })

& $refresh
$timer.Start(); $reapplyTimer.Start()

[void]$form.ShowDialog()
$timer.Stop(); $reapplyTimer.Stop()
