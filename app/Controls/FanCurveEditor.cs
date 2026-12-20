using System;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using LegionFanControl.Models;
using LegionFanControl.Services;

namespace LegionFanControl.Controls
{
    public sealed class FanCurveEditor : FrameworkElement
    {
        private const int Points = LenovoWmiService.PointCount;
        private const double PadLeft = 58;
        private const double PadRight = 18;
        private const double PadTop = 34;
        private const double PadBottom = 50;

        private static readonly Typeface NormalTypeface = new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        private static readonly Typeface BoldTypeface = new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

        private static readonly Brush BgBrush = Freeze(new SolidColorBrush(Color.FromRgb(17, 21, 30)));
        private static readonly Brush GridPenBrush = Freeze(new SolidColorBrush(Color.FromRgb(34, 41, 58)));
        private static readonly Brush AxisTextBrush = Freeze(new SolidColorBrush(Color.FromRgb(148, 163, 184)));
        private static readonly Brush AccentBrush = Freeze(new SolidColorBrush(Color.FromRgb(139, 92, 246)));
        private static readonly Brush AccentBrightBrush = Freeze(new SolidColorBrush(Color.FromRgb(167, 139, 250)));
        private static readonly Brush HoverBgBrush = Freeze(new SolidColorBrush(Color.FromArgb(32, 139, 92, 246)));
        private static readonly Brush CpuBrush = Freeze(new SolidColorBrush(Color.FromRgb(59, 130, 246)));
        private static readonly Brush CpuBandBrush = Freeze(new SolidColorBrush(Color.FromArgb(28, 59, 130, 246)));
        private static readonly Brush GpuBrush = Freeze(new SolidColorBrush(Color.FromRgb(16, 185, 129)));
        private static readonly Brush GpuBandBrush = Freeze(new SolidColorBrush(Color.FromArgb(28, 16, 185, 129)));
        private static readonly Brush LockBrush = Freeze(new SolidColorBrush(Color.FromRgb(100, 116, 139)));
        private static readonly Brush NodeStrokeBrush = Freeze(new SolidColorBrush(Color.FromRgb(241, 245, 249)));
        private static readonly Brush NodeLabelBrush = Freeze(new SolidColorBrush(Color.FromRgb(226, 232, 240)));

        private int[] _levels = { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 };
        private FanTableInfo _tableInfo;
        private int? _cpuTemp;
        private int? _gpuTemp;
        private int _cpuPoint = -1;
        private int _gpuPoint = -1;
        private int _dragIndex = -1;
        private int _hoverIndex = -1;

        public event Action<int[]> CurveChanged;

        public FanCurveEditor()
        {
            Cursor = Cursors.Hand;
            ClipToBounds = true;
            Focusable = false;
        }

        public int[] Levels => (int[])_levels.Clone();

        public void SetTableInfo(FanTableInfo info)
        {
            _tableInfo = info;
            int max = MaxLevel;
            _levels = LenovoWmiService.FixCurve(_levels, max);
            UpdateActiveSensorPoints();
            InvalidateVisual();
        }

        public void SetLevels(int[] levels, bool notify = false)
        {
            _levels = LenovoWmiService.FixCurve(levels, MaxLevel);
            InvalidateVisual();
            if (notify)
            {
                CurveChanged?.Invoke(Levels);
            }
        }

        public void SetLiveTemps(int? cpuTemp, int? gpuTemp)
        {
            if (_cpuTemp == cpuTemp && _gpuTemp == gpuTemp) return;
            _cpuTemp = cpuTemp;
            _gpuTemp = gpuTemp;
            UpdateActiveSensorPoints();
            InvalidateVisual();
        }

        private int MaxLevel => _tableInfo != null ? _tableInfo.MaxLevel : 10;

        private void UpdateActiveSensorPoints()
        {
            _cpuPoint = GetSensorPoint(_cpuTemp, _tableInfo?.CpuTemps);
            _gpuPoint = GetSensorPoint(_gpuTemp, _tableInfo?.GpuTemps);
        }

        private static int GetSensorPoint(int? temp, int[] thresholds)
        {
            if (!temp.HasValue || thresholds == null || thresholds.Length == 0) return -1;
            int idx = 0;
            int count = Math.Min(Points, thresholds.Length);
            for (int i = 0; i < count; i++)
            {
                if (temp.Value >= thresholds[i]) idx = i;
            }
            return idx;
        }

        private double PlotWidth => Math.Max(40, ActualWidth - PadLeft - PadRight);
        private double PlotHeight => Math.Max(40, ActualHeight - PadTop - PadBottom);
        private double ColWidth => PlotWidth / Points;

        private double GetPointX(int index) => PadLeft + (index + 0.5) * ColWidth;

        private double GetPointY(int level)
        {
            int max = MaxLevel;
            double ratio = (double)(max - level) / Math.Max(1, max - 1);
            return PadTop + ratio * PlotHeight;
        }

        private int GetColAt(double x)
        {
            int col = (int)Math.Floor((x - PadLeft) / ColWidth);
            return Math.Max(0, Math.Min(Points - 1, col));
        }

        private int GetLevelAt(double y)
        {
            int max = MaxLevel;
            double raw = max - (y - PadTop) / PlotHeight * (max - 1);
            return Math.Max(1, Math.Min(max, (int)Math.Round(raw)));
        }

        private bool SetPoint(int index, int value)
        {
            if (index < 0 || index >= Points - 1) return false; // Point 10 locked to max
            int max = MaxLevel;
            int clamped = Math.Max(1, Math.Min(max, value));
            if (_levels[index] == clamped) return false;

            _levels[index] = clamped;
            for (int j = index + 1; j < Points; j++)
            {
                if (_levels[j] < clamped) _levels[j] = clamped;
            }
            for (int j = index - 1; j >= 0; j--)
            {
                if (_levels[j] > clamped) _levels[j] = clamped;
            }
            _levels[Points - 1] = max;

            InvalidateVisual();
            CurveChanged?.Invoke(Levels);
            return true;
        }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonDown(e);
            Point pos = e.GetPosition(this);
            int col = GetColAt(pos.X);
            _dragIndex = col;
            _hoverIndex = col;
            CaptureMouse();
            SetPoint(col, GetLevelAt(pos.Y));
            InvalidateVisual();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            Point pos = e.GetPosition(this);
            if (_dragIndex >= 0)
            {
                SetPoint(_dragIndex, GetLevelAt(pos.Y));
                return;
            }

            int col = GetColAt(pos.X);
            if (col != _hoverIndex)
            {
                _hoverIndex = col;
                InvalidateVisual();
            }
        }

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonUp(e);
            if (_dragIndex >= 0)
            {
                _dragIndex = -1;
                if (IsMouseCaptured) ReleaseMouseCapture();
                InvalidateVisual();
            }
        }

        protected override void OnMouseLeave(MouseEventArgs e)
        {
            base.OnMouseLeave(e);
            if (_dragIndex < 0 && _hoverIndex >= 0)
            {
                _hoverIndex = -1;
                InvalidateVisual();
            }
        }

        protected override void OnMouseWheel(MouseWheelEventArgs e)
        {
            base.OnMouseWheel(e);
            int target = _dragIndex >= 0 ? _dragIndex : _hoverIndex;
            if (target >= 0 && target < Points - 1)
            {
                int delta = e.Delta > 0 ? 1 : -1;
                if (SetPoint(target, _levels[target] + delta))
                {
                    e.Handled = true;
                }
            }
        }

        protected override void OnRender(DrawingContext dc)
        {
            base.OnRender(dc);
            if (ActualWidth < 120 || ActualHeight < 100) return;

            double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            int max = MaxLevel;
            double plotBottom = PadTop + PlotHeight;
            double cw = ColWidth;

            // Background rounded card surface
            dc.DrawRoundedRectangle(BgBrush, new Pen(GridPenBrush, 1), new Rect(0.5, 0.5, ActualWidth - 1, ActualHeight - 1), 8, 8);

            // Hovered / dragged column tint
            int activeCol = _dragIndex >= 0 ? _dragIndex : _hoverIndex;
            if (activeCol >= 0)
            {
                dc.DrawRectangle(HoverBgBrush, null, new Rect(PadLeft + activeCol * cw, PadTop, cw, PlotHeight));
            }

            // Live CPU / GPU temperature column bands
            if (_cpuPoint >= 0)
            {
                dc.DrawRectangle(CpuBandBrush, null, new Rect(PadLeft + _cpuPoint * cw, PadTop, cw * 0.5, PlotHeight));
            }
            if (_gpuPoint >= 0)
            {
                dc.DrawRectangle(GpuBandBrush, null, new Rect(PadLeft + _gpuPoint * cw + cw * 0.5, PadTop, cw * 0.5, PlotHeight));
            }

            // Horizontal RPM grid lines & Y-axis labels
            Pen gridPen = new Pen(GridPenBrush, 1);
            gridPen.Freeze();
            int[] cpuRpms = _tableInfo?.CpuRpm;
            for (int lv = 1; lv <= max; lv++)
            {
                double y = GetPointY(lv);
                dc.DrawLine(gridPen, new Point(PadLeft, y), new Point(ActualWidth - PadRight, y));
                string rpmLabel = FormatRpm(cpuRpms, lv);
                FormattedText ft = CreateText(rpmLabel, 11, AxisTextBrush, false, dpi);
                dc.DrawText(ft, new Point(PadLeft - ft.Width - 8, y - ft.Height / 2));
            }
            dc.DrawText(CreateText("RPM", 10, AxisTextBrush, true, dpi), new Point(12, 8));

            // Vertical subtle column ticks
            Pen vGridPen = new Pen(Freeze(new SolidColorBrush(Color.FromArgb(90, 34, 41, 58))), 1);
            vGridPen.Freeze();
            for (int i = 0; i < Points; i++)
            {
                double x = GetPointX(i);
                dc.DrawLine(vGridPen, new Point(x, PadTop), new Point(x, plotBottom));
            }

            // Build curve points
            Point[] pts = new Point[Points];
            for (int i = 0; i < Points; i++)
            {
                pts[i] = new Point(GetPointX(i), GetPointY(_levels[i]));
            }

            // Area fill polygon under curve
            StreamGeometry fillGeo = new StreamGeometry();
            using (StreamGeometryContext sgc = fillGeo.Open())
            {
                sgc.BeginFigure(new Point(pts[0].X, plotBottom), true, true);
                for (int i = 0; i < Points; i++)
                {
                    sgc.LineTo(pts[i], true, false);
                }
                sgc.LineTo(new Point(pts[Points - 1].X, plotBottom), true, false);
            }
            fillGeo.Freeze();

            LinearGradientBrush areaBrush = new LinearGradientBrush(
                Color.FromArgb(96, 139, 92, 246),
                Color.FromArgb(8, 139, 92, 246),
                new Point(0, 0),
                new Point(0, 1));
            areaBrush.Freeze();
            dc.DrawGeometry(areaBrush, null, fillGeo);

            // Curve polyline
            StreamGeometry lineGeo = new StreamGeometry();
            using (StreamGeometryContext sgc = lineGeo.Open())
            {
                sgc.BeginFigure(pts[0], false, false);
                for (int i = 1; i < Points; i++)
                {
                    sgc.LineTo(pts[i], true, false);
                }
            }
            lineGeo.Freeze();
            Pen linePen = new Pen(AccentBrush, 2.8) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            linePen.Freeze();
            dc.DrawGeometry(null, linePen, lineGeo);

            // Curve control points
            Pen nodePen = new Pen(NodeStrokeBrush, 2.0);
            nodePen.Freeze();
            for (int i = 0; i < Points; i++)
            {
                bool locked = i == Points - 1;
                bool active = i == _dragIndex || (_dragIndex < 0 && i == _hoverIndex);
                double r = active ? 8.5 : 6.0;
                Brush fill = locked ? LockBrush : (active ? AccentBrightBrush : AccentBrush);

                if (active && !locked)
                {
                    dc.DrawEllipse(Freeze(new SolidColorBrush(Color.FromArgb(65, 167, 139, 250))), null, pts[i], r + 5, r + 5);
                }

                dc.DrawEllipse(fill, nodePen, pts[i], r, r);

                string nodeText = locked ? "max" : _levels[i].ToString(CultureInfo.InvariantCulture);
                FormattedText nt = CreateText(nodeText, 11, locked ? AxisTextBrush : NodeLabelBrush, true, dpi);
                dc.DrawText(nt, new Point(pts[i].X - nt.Width / 2, pts[i].Y - r - nt.Height - 2));
            }

            // X-axis CPU & GPU temperature labels
            int[] cpuTemps = _tableInfo?.CpuTemps;
            int[] gpuTemps = _tableInfo?.GpuTemps;
            dc.DrawText(CreateText("CPU", 11, CpuBrush, true, dpi), new Point(12, plotBottom + 8));
            dc.DrawText(CreateText("GPU", 11, GpuBrush, true, dpi), new Point(12, plotBottom + 26));

            for (int i = 0; i < Points; i++)
            {
                double x = GetPointX(i);
                if (cpuTemps != null && i < cpuTemps.Length)
                {
                    FormattedText ct = CreateText($"{cpuTemps[i]}°", 11, CpuBrush, i == _cpuPoint, dpi);
                    dc.DrawText(ct, new Point(x - ct.Width / 2, plotBottom + 8));
                }
                if (gpuTemps != null && i < gpuTemps.Length)
                {
                    FormattedText gt = CreateText($"{gpuTemps[i]}°", 11, GpuBrush, i == _gpuPoint, dpi);
                    dc.DrawText(gt, new Point(x - gt.Width / 2, plotBottom + 26));
                }
            }

            // Top status / hover inspector line
            if (activeCol >= 0)
            {
                int lv = _levels[activeCol];
                string cpuRpm = FormatRpm(_tableInfo?.CpuRpm, lv);
                string gpuRpm = FormatRpm(_tableInfo?.GpuRpm, lv);
                string cpuT = (cpuTemps != null && activeCol < cpuTemps.Length) ? $"{cpuTemps[activeCol]}°C" : "--";
                string gpuT = (gpuTemps != null && activeCol < gpuTemps.Length) ? $"{gpuTemps[activeCol]}°C" : "--";
                string suffix = activeCol == Points - 1 ? "  (locked to max for thermal safety)" : "  (drag or scroll wheel)";
                string hint = $"Point {activeCol + 1}:  CPU {cpuRpm} rpm @ {cpuT}   |   GPU {gpuRpm} rpm @ {gpuT}{suffix}";
                dc.DrawText(CreateText(hint, 12, AccentBrightBrush, true, dpi), new Point(PadLeft, 7));
            }
            else
            {
                string cpuLive = _cpuTemp.HasValue && _cpuPoint >= 0 ? $"CPU {_cpuTemp}°C -> Pt {_cpuPoint + 1}" : "CPU --";
                string gpuLive = _gpuTemp.HasValue && _gpuPoint >= 0 ? $"GPU {_gpuTemp}°C -> Pt {_gpuPoint + 1}" : "GPU --";
                string live = $"{cpuLive}     {gpuLive}     •   Drag points or scroll column to customize";
                dc.DrawText(CreateText(live, 11.5, AxisTextBrush, false, dpi), new Point(PadLeft, 8));
            }
        }

        private static string FormatRpm(int[] arr, int level)
        {
            if (arr != null && level >= 1 && level <= arr.Length)
            {
                return arr[level - 1].ToString(CultureInfo.InvariantCulture);
            }
            return "?";
        }

        private static FormattedText CreateText(string text, double size, Brush brush, bool bold, double pixelsPerDip)
        {
            return new FormattedText(
                text ?? string.Empty,
                CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight,
                bold ? BoldTypeface : NormalTypeface,
                size,
                brush,
                pixelsPerDip);
        }

        private static T Freeze<T>(T freezable) where T : Freezable
        {
            if (freezable.CanFreeze) freezable.Freeze();
            return freezable;
        }
    }
}
