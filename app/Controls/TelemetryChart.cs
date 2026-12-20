using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using LegionFanControl.Models;

namespace LegionFanControl.Controls
{
    public sealed class TelemetryChart : FrameworkElement
    {
        private const double PadLeft = 46;
        private const double PadRight = 56;
        private const double PadTop = 28;
        private const double PadBottom = 26;

        private static readonly Typeface NormalTypeface = new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        private static readonly Typeface BoldTypeface = new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

        private static readonly Brush BgBrush = Freeze(new SolidColorBrush(Color.FromRgb(17, 21, 30)));
        private static readonly Brush BorderBrush = Freeze(new SolidColorBrush(Color.FromRgb(34, 41, 58)));
        private static readonly Brush TextBrush = Freeze(new SolidColorBrush(Color.FromRgb(148, 163, 184)));
        private static readonly Brush CpuTempBrush = Freeze(new SolidColorBrush(Color.FromRgb(59, 130, 246)));
        private static readonly Brush GpuTempBrush = Freeze(new SolidColorBrush(Color.FromRgb(16, 185, 129)));
        private static readonly Brush Fan1Brush = Freeze(new SolidColorBrush(Color.FromRgb(167, 139, 250)));
        private static readonly Brush Fan2Brush = Freeze(new SolidColorBrush(Color.FromRgb(245, 158, 11)));

        private List<TelemetrySample> _samples = new List<TelemetrySample>();
        private int _maxRpmScale = 5000;

        public TelemetryChart()
        {
            ClipToBounds = true;
        }

        public void SetSamples(IReadOnlyList<TelemetrySample> samples, int maxRpmHint)
        {
            _samples = samples != null ? samples.ToList() : new List<TelemetrySample>();
            _maxRpmScale = Math.Max(3000, ((maxRpmHint + 999) / 1000) * 1000);
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            base.OnRender(dc);
            if (ActualWidth < 140 || ActualHeight < 100) return;

            double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            double plotW = Math.Max(40, ActualWidth - PadLeft - PadRight);
            double plotH = Math.Max(40, ActualHeight - PadTop - PadBottom);
            double plotB = PadTop + plotH;

            dc.DrawRoundedRectangle(BgBrush, new Pen(BorderBrush, 1), new Rect(0.5, 0.5, ActualWidth - 1, ActualHeight - 1), 8, 8);

            // Grid lines (20..100 C on left, 0..maxRpm on right)
            Pen gridPen = new Pen(BorderBrush, 1);
            gridPen.Freeze();

            const double minTemp = 20.0;
            const double maxTemp = 100.0;
            for (int step = 0; step <= 4; step++)
            {
                double frac = step / 4.0;
                double y = plotB - frac * plotH;
                dc.DrawLine(gridPen, new Point(PadLeft, y), new Point(PadLeft + plotW, y));

                int tempVal = (int)Math.Round(minTemp + frac * (maxTemp - minTemp));
                FormattedText lt = CreateText($"{tempVal}°", 10.5, TextBrush, false, dpi);
                dc.DrawText(lt, new Point(PadLeft - lt.Width - 6, y - lt.Height / 2));

                int rpmVal = (int)Math.Round(frac * _maxRpmScale);
                FormattedText rt = CreateText($"{rpmVal}", 10.5, TextBrush, false, dpi);
                dc.DrawText(rt, new Point(PadLeft + plotW + 6, y - rt.Height / 2));
            }

            // Axis captions + legend
            dc.DrawText(CreateText("°C", 10, TextBrush, true, dpi), new Point(12, 8));
            dc.DrawText(CreateText("RPM", 10, TextBrush, true, dpi), new Point(ActualWidth - 36, 8));
            DrawLegend(dc, dpi);

            if (_samples.Count < 2)
            {
                FormattedText empty = CreateText("Collecting live telemetry samples...", 12, TextBrush, false, dpi);
                dc.DrawText(empty, new Point(PadLeft + (plotW - empty.Width) / 2, PadTop + (plotH - empty.Height) / 2));
                return;
            }

            int count = _samples.Count;
            DrawSeries(dc, count, i => _samples[i].Fan1Rpm, 0, _maxRpmScale, plotW, plotH, plotB, Fan1Brush, true);
            DrawSeries(dc, count, i => _samples[i].Fan2Rpm, 0, _maxRpmScale, plotW, plotH, plotB, Fan2Brush, true);
            DrawSeries(dc, count, i => _samples[i].CpuTemp, minTemp, maxTemp, plotW, plotH, plotB, CpuTempBrush, false);
            DrawSeries(dc, count, i => _samples[i].GpuTemp, minTemp, maxTemp, plotW, plotH, plotB, GpuTempBrush, false);

            // Time labels at bottom
            FormattedText startFt = CreateText(_samples[0].Timestamp.ToString("HH:mm:ss", CultureInfo.InvariantCulture), 10, TextBrush, false, dpi);
            FormattedText endFt = CreateText(_samples[count - 1].Timestamp.ToString("HH:mm:ss", CultureInfo.InvariantCulture), 10, TextBrush, false, dpi);
            dc.DrawText(startFt, new Point(PadLeft, plotB + 6));
            dc.DrawText(endFt, new Point(PadLeft + plotW - endFt.Width, plotB + 6));
        }

        private void DrawLegend(DrawingContext dc, double dpi)
        {
            double x = PadLeft;
            (string Label, Brush Color)[] items =
            {
                ("CPU Temp", CpuTempBrush),
                ("GPU Temp", GpuTempBrush),
                ("Fan 1 RPM (dashed)", Fan1Brush),
                ("Fan 2 RPM (dashed)", Fan2Brush)
            };

            foreach (var item in items)
            {
                dc.DrawRoundedRectangle(item.Color, null, new Rect(x, 11, 10, 4), 2, 2);
                FormattedText ft = CreateText(item.Label, 11, TextBrush, false, dpi);
                dc.DrawText(ft, new Point(x + 14, 6));
                x += 14 + ft.Width + 16;
            }
        }

        private static void DrawSeries(
            DrawingContext dc,
            int count,
            Func<int, int?> valueSelector,
            double minVal,
            double maxVal,
            double plotW,
            double plotH,
            double plotB,
            Brush brush,
            bool dashed)
        {
            StreamGeometry geo = new StreamGeometry();
            bool hasOpenFigure = false;

            using (StreamGeometryContext sgc = geo.Open())
            {
                for (int i = 0; i < count; i++)
                {
                    int? raw = valueSelector(i);
                    if (!raw.HasValue)
                    {
                        hasOpenFigure = false;
                        continue;
                    }

                    double x = PadLeft + (count == 1 ? 0 : (double)i / (count - 1) * plotW);
                    double norm = Math.Max(0, Math.Min(1, (raw.Value - minVal) / Math.Max(1.0, maxVal - minVal)));
                    double y = plotB - norm * plotH;
                    Point pt = new Point(x, y);

                    if (!hasOpenFigure)
                    {
                        sgc.BeginFigure(pt, false, false);
                        hasOpenFigure = true;
                    }
                    else
                    {
                        sgc.LineTo(pt, true, false);
                    }
                }
            }

            geo.Freeze();
            Pen pen = new Pen(brush, dashed ? 1.6 : 2.2);
            if (dashed)
            {
                pen.DashStyle = new DashStyle(new double[] { 4, 3 }, 0);
            }
            pen.Freeze();
            dc.DrawGeometry(null, pen, geo);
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
