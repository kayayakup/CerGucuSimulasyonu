using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace CerGucuSimulasyonu.ViewModels
{
    public class LiveChartsControl : FrameworkElement
    {
        private readonly List<double> _primaryValues = new();
        private readonly List<double> _secondaryValues = new();
        private readonly List<string> _labels = new();

        #region Dependency Properties / Public Properties

        public string Title { get; set; } = "Grafik";
        public string YAxisTitle { get; set; } = "Değer";
        public string XAxisTitle { get; set; } = "Zaman";

        public Brush LineColor { get; set; } = new SolidColorBrush(Color.FromRgb(56, 189, 248)); // Sky
        public Brush SecondaryLineColor { get; set; } = new SolidColorBrush(Color.FromRgb(250, 204, 21)); // Amber/Yellow
        public bool HasSecondarySeries { get; set; } = false;
        public string PrimaryLegend { get; set; } = "Seri 1";
        public string SecondaryLegend { get; set; } = "Seri 2";

        public Brush BackgroundColor { get; set; } = new SolidColorBrush(Color.FromRgb(15, 23, 42));
        public Brush GridLineColor { get; set; } = new SolidColorBrush(Color.FromArgb(40, 148, 163, 184));
        public Brush TextColor { get; set; } = new SolidColorBrush(Color.FromRgb(203, 213, 225));
        public Brush TitleColor { get; set; } = new SolidColorBrush(Color.FromRgb(248, 250, 252));

        public double MinY { get; set; } = 0;
        public double MaxY { get; set; } = 100;
        public bool AutoScale { get; set; } = true;
        public int MaxPoints { get; set; } = 50;

        #endregion

        #region Data Methods

        public void AddPoint(double primaryVal, double? secondaryVal = null, string? timeLabel = null)
        {
            _primaryValues.Add(primaryVal);

            if (secondaryVal.HasValue)
            {
                HasSecondarySeries = true;
                _secondaryValues.Add(secondaryVal.Value);
            }
            else if (HasSecondarySeries)
            {
                _secondaryValues.Add(0);
            }

            _labels.Add(timeLabel ?? DateTime.Now.ToString("HH:mm:ss"));

            while (_primaryValues.Count > MaxPoints)
            {
                _primaryValues.RemoveAt(0);
                if (HasSecondarySeries && _secondaryValues.Count > 0)
                    _secondaryValues.RemoveAt(0);
                if (_labels.Count > 0)
                    _labels.RemoveAt(0);
            }

            InvalidateVisual();
        }

        public void Clear()
        {
            _primaryValues.Clear();
            _secondaryValues.Clear();
            _labels.Clear();
            InvalidateVisual();
        }

        #endregion

        #region Rendering

        protected override void OnRender(DrawingContext dc)
        {
            base.OnRender(dc);

            if (ActualWidth <= 80 || ActualHeight <= 70)
                return;

            DrawBackground(dc);
            DrawHeader(dc, out double headerHeight);
            DrawGridAndAxes(dc, headerHeight, out double minY, out double maxY, out double plotLeft, out double plotTop, out double plotWidth, out double plotHeight);
            DrawDataSeries(dc, minY, maxY, plotLeft, plotTop, plotWidth, plotHeight);
        }

        private void DrawBackground(DrawingContext dc)
        {
            var bgRect = new Rect(0, 0, ActualWidth, ActualHeight);
            dc.DrawRoundedRectangle(BackgroundColor, null, bgRect, 8, 8);
        }

        private void DrawHeader(DrawingContext dc, out double headerHeight)
        {
            headerHeight = 56;

            // Başlık - 1. Satır
            DrawText(dc, Title, 13.5, FontWeights.Bold, TitleColor, new Point(14, 8));

            // Lejantlar + Anlık Değerler - 2. Satır
            double curX = 14;
            string priValue = _primaryValues.Count > 0 ? $": {_primaryValues[^1]:N1}" : "";
            string priText = PrimaryLegend + priValue;

            dc.DrawRoundedRectangle(LineColor, null, new Rect(curX, 34, 11, 11), 2, 2);
            DrawText(dc, priText, 11.5, FontWeights.SemiBold, TextColor, new Point(curX + 16, 31));
            var ftPri = MeasureText(priText, 11.5, FontWeights.SemiBold);
            curX += ftPri.Width + 32;

            if (HasSecondarySeries)
            {
                string secValue = _secondaryValues.Count > 0 ? $": {_secondaryValues[^1]:N1}" : "";
                string secText = SecondaryLegend + secValue;
                dc.DrawRoundedRectangle(SecondaryLineColor, null, new Rect(curX, 34, 11, 11), 2, 2);
                DrawText(dc, secText, 11.5, FontWeights.SemiBold, TextColor, new Point(curX + 16, 31));
            }
        }

        private void DrawGridAndAxes(DrawingContext dc, double headerHeight, out double minY, out double maxY, out double plotLeft, out double plotTop, out double plotWidth, out double plotHeight)
        {
            plotLeft = 68;
            plotTop = headerHeight + 6;
            plotWidth = Math.Max(20, ActualWidth - plotLeft - 18);
            plotHeight = Math.Max(20, ActualHeight - plotTop - 32);

            minY = MinY;
            maxY = MaxY;

            if (AutoScale && _primaryValues.Count > 0)
            {
                double minData = double.MaxValue;
                double maxData = double.MinValue;

                foreach (var v in _primaryValues)
                {
                    if (v < minData) minData = v;
                    if (v > maxData) maxData = v;
                }
                if (HasSecondarySeries)
                {
                    foreach (var v in _secondaryValues)
                    {
                        if (v < minData) minData = v;
                        if (v > maxData) maxData = v;
                    }
                }

                if (minData < maxData)
                {
                    double margin = (maxData - minData) * 0.15;
                    minY = Math.Floor(minData - margin);
                    maxY = Math.Ceiling(maxData + margin);
                }
            }

            if (Math.Abs(maxY - minY) < 0.001)
            {
                maxY = minY + 10;
            }

            double range = maxY - minY;
            var gridPen = new Pen(GridLineColor, 1) { DashStyle = new DashStyle(new double[] { 3, 4 }, 0) };
            var axisPen = new Pen(new SolidColorBrush(Color.FromArgb(120, 148, 163, 184)), 1);

            // Y Eksen Çizgileri ve Değerleri (5 çizgi / 4 aralık)
            for (int i = 0; i <= 4; i++)
            {
                double val = minY + (range * i / 4.0);
                double y = (plotTop + plotHeight) - ((val - minY) / range * plotHeight);

                dc.DrawLine(gridPen, new Point(plotLeft, y), new Point(plotLeft + plotWidth, y));

                string label = Math.Abs(val) >= 10000
                    ? $"{(val / 1000.0):0.#}k"
                    : $"{val:0}";

                var ftLabel = MeasureText(label, 11, FontWeights.Normal);
                DrawText(dc, label, 11, FontWeights.Normal, TextColor, new Point(Math.Max(6, plotLeft - ftLabel.Width - 10), y - 7));
            }

            // Eksen Çerçevesi
            dc.DrawLine(axisPen, new Point(plotLeft, plotTop), new Point(plotLeft, plotTop + plotHeight));
            dc.DrawLine(axisPen, new Point(plotLeft, plotTop + plotHeight), new Point(plotLeft + plotWidth, plotTop + plotHeight));

            // X Eksen Zaman Etiketleri (Başlangıç, Orta, Bitiş)
            if (_labels.Count > 1)
            {
                int count = _labels.Count;
                int[] sampleIndices = count >= 5
                    ? new[] { 0, count / 2, count - 1 }
                    : new[] { 0, count - 1 };

                foreach (int idx in sampleIndices)
                {
                    if (idx < 0 || idx >= count) continue;
                    double x = plotLeft + ((double)idx / (count - 1) * plotWidth);
                    var ftTime = MeasureText(_labels[idx], 10.5, FontWeights.Normal);
                    double textX = idx == 0
                        ? plotLeft
                        : idx == count - 1
                            ? Math.Max(plotLeft, plotLeft + plotWidth - ftTime.Width)
                            : Math.Max(plotLeft, Math.Min(plotLeft + plotWidth - ftTime.Width, x - ftTime.Width / 2));
                    DrawText(dc, _labels[idx], 10.5, FontWeights.Normal, TextColor, new Point(textX, plotTop + plotHeight + 8));
                }
            }
        }

        private void DrawDataSeries(DrawingContext dc, double minY, double maxY, double plotLeft, double plotTop, double plotWidth, double plotHeight)
        {
            if (_primaryValues.Count < 2) return;

            double range = maxY - minY;
            double stepX = plotWidth / (_primaryValues.Count - 1);
            double bottomY = plotTop + plotHeight;

            // 1. Primary Area Soft Fill + Stroke
            var areaGeo = new StreamGeometry();
            using (var ctx = areaGeo.Open())
            {
                double firstY = Math.Max(plotTop, Math.Min(bottomY, bottomY - ((_primaryValues[0] - minY) / range * plotHeight)));
                ctx.BeginFigure(new Point(plotLeft, bottomY), true, true);
                ctx.LineTo(new Point(plotLeft, firstY), false, false);
                for (int i = 1; i < _primaryValues.Count; i++)
                {
                    double x = plotLeft + (i * stepX);
                    double y = Math.Max(plotTop, Math.Min(bottomY, bottomY - ((_primaryValues[i] - minY) / range * plotHeight)));
                    ctx.LineTo(new Point(x, y), false, false);
                }
                ctx.LineTo(new Point(plotLeft + plotWidth, bottomY), false, false);
            }
            areaGeo.Freeze();
            if (LineColor is SolidColorBrush scb)
            {
                var fillBrush = new LinearGradientBrush(
                    Color.FromArgb(65, scb.Color.R, scb.Color.G, scb.Color.B),
                    Color.FromArgb(5, scb.Color.R, scb.Color.G, scb.Color.B),
                    90);
                fillBrush.Freeze();
                dc.DrawGeometry(fillBrush, null, areaGeo);
            }

            var primaryGeo = new StreamGeometry();
            Point lastPrimaryPt = default;
            using (var ctx = primaryGeo.Open())
            {
                for (int i = 0; i < _primaryValues.Count; i++)
                {
                    double x = plotLeft + (i * stepX);
                    double y = bottomY - ((_primaryValues[i] - minY) / range * plotHeight);
                    y = Math.Max(plotTop, Math.Min(bottomY, y));
                    lastPrimaryPt = new Point(x, y);

                    if (i == 0) ctx.BeginFigure(lastPrimaryPt, false, false);
                    else ctx.LineTo(lastPrimaryPt, true, true);
                }
            }
            primaryGeo.Freeze();
            dc.DrawGeometry(null, new Pen(LineColor, 2.5), primaryGeo);
            dc.DrawEllipse(LineColor, null, lastPrimaryPt, 4, 4);

            // 2. Secondary Series
            if (HasSecondarySeries && _secondaryValues.Count >= 2)
            {
                var secGeo = new StreamGeometry();
                Point lastSecPt = default;
                using (var ctx = secGeo.Open())
                {
                    for (int i = 0; i < _secondaryValues.Count && i < _primaryValues.Count; i++)
                    {
                        double x = plotLeft + (i * stepX);
                        double y = bottomY - ((_secondaryValues[i] - minY) / range * plotHeight);
                        y = Math.Max(plotTop, Math.Min(bottomY, y));
                        lastSecPt = new Point(x, y);

                        if (i == 0) ctx.BeginFigure(lastSecPt, false, false);
                        else ctx.LineTo(lastSecPt, true, true);
                    }
                }
                secGeo.Freeze();
                dc.DrawGeometry(null, new Pen(SecondaryLineColor, 2.2), secGeo);
                dc.DrawEllipse(SecondaryLineColor, null, lastSecPt, 3.5, 3.5);
            }
        }

        private FormattedText MeasureText(string text, double size, FontWeight weight)
        {
            return new FormattedText(
                text,
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, weight, FontStretches.Normal),
                size,
                TextColor,
                VisualTreeHelper.GetDpi(this).PixelsPerDip);
        }

        private void DrawText(DrawingContext dc, string text, double size, FontWeight weight, Brush color, Point pos, double rotate = 0)
        {
            var ft = new FormattedText(
                text,
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, weight, FontStretches.Normal),
                size,
                color,
                VisualTreeHelper.GetDpi(this).PixelsPerDip);

            if (Math.Abs(rotate) > 0.01)
            {
                dc.PushTransform(new RotateTransform(rotate, pos.X, pos.Y));
                dc.DrawText(ft, pos);
                dc.Pop();
            }
            else
            {
                dc.DrawText(ft, pos);
            }
        }

        #endregion
    }
}
