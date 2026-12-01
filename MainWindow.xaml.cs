using System;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using CerGucuSimulasyonu.Models;
using CerGucuSimulasyonu.ViewModels;

namespace CerGucuSimulasyonu
{
    public partial class MainWindow : Window
    {
        private MainViewModel ViewModel => (MainViewModel)DataContext;

        // The two schematic lanes are spaced for readability; their real lateral separation is not documented.
        private const double H1_Y = 195;
        private const double H2_Y = 335;
        private const double TRAFO_Y = 75; // Trafoları rayların üstüne bağımsız alarak istasyon ve seksiyonlarla çakışmasını önle
        private const double MARGIN_L = 100;
        private const double MARGIN_R = 100;
        private const double BASE_LINE_PX = 5400; // 18 km hat için ferah, rahat okunabilir piksel genişliği

        // Interaction state
        private bool _isDragging = false;
        private object? _draggedItem = null;
        private double _dragStartMouseX = 0;
        private double _dragItemOriginalKm = 0;
        private Point? _regionStartPoint = null;
        private Rectangle? _previewRect = null;
        private object? _pendingItem;
        private List<(double Position, double H1Elevation, double H2Elevation)> _trackElevationProfile = new();

        private DispatcherTimer? _uiAnimationTimer;
        private SimulationData? _hookedData;
        private bool _redrawQueued;

        private readonly Dictionary<TrenKonumu, Border> _trainVisuals = new();
        private readonly Dictionary<TrafoMerkezi, Border> _substationVisuals = new();
        private readonly Dictionary<KatenerSeksiyonu, Border> _catenarySectionVisuals = new();
        private Polyline? _h1Line;
        private Polyline? _h2Line;

        public MainWindow()
        {
            InitializeComponent();
            DataContext = new MainViewModel();

            Loaded += (s, e) =>
            {
                // Grafikleri ViewModel'e bağla
                ViewModel.PowerChart = ChartSistemGucu;
                ViewModel.VoltageChart = ChartGerilim;
                ViewModel.SelectedTrainSpeedChart = ChartSeciliTren;

                HookEvents();
                Redraw();
                StartUiRenderLoop();

                // Parametre & Çekiş Gücü Başlangıç Sihirbazını Aç
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    OpenStartupWizard();
                }), DispatcherPriority.ApplicationIdle);
            };
        }

        private void StartUiRenderLoop()
        {
            _uiAnimationTimer = new DispatcherTimer(DispatcherPriority.Render)
            {
                Interval = TimeSpan.FromMilliseconds(100) // 10 FPS canvas tazeleme
            };
            _uiAnimationTimer.Tick += (s, e) =>
            {
                if (ViewModel.IsSimulationRunning)
                {
                    UpdateSimulationVisuals();
                }
            };
            _uiAnimationTimer.Start();
        }

        private void HookEvents()
        {
            if (ViewModel == null) return;

            ViewModel.PropertyChanged += (s, e) =>
            {
                if (e.PropertyName == nameof(MainViewModel.Data))
                {
                    HookDataEvents(ViewModel.Data);
                    QueueRedraw();
                }
                else if (e.PropertyName is nameof(MainViewModel.ZoomLevel) or nameof(MainViewModel.SelectedItem))
                {
                    Redraw();
                }
            };

            HookDataEvents(ViewModel.Data);
        }

        private void HookDataEvents(SimulationData data)
        {
            if (_hookedData is not null)
            {
                _hookedData.PropertyChanged -= Data_PropertyChanged;
                HookCollections(_hookedData, false);
            }

            _hookedData = data;
            _hookedData.PropertyChanged += Data_PropertyChanged;
            HookCollections(_hookedData, true);
        }

        private void Data_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(SimulationData.HatUzunlugu))
            {
                Redraw();
            }
        }

        private void HookCollections(SimulationData data, bool subscribe)
        {
            INotifyCollectionChanged[] collections =
            {
                data.HatEgimleri,
                data.HatKurplari,
                data.TrafoMerkezleri,
                data.RayParalellemeleri,
                data.Istasyonlar,
                data.HizLimitleri,
                data.KatenerSeksiyonlari,
                data.SeksiyonAyiricilar,
                data.Trenler
            };
            foreach (var collection in collections)
            {
                if (subscribe)
                {
                    collection.CollectionChanged += DataCollection_CollectionChanged;
                }
                else
                {
                    collection.CollectionChanged -= DataCollection_CollectionChanged;
                }
            }
        }

        private void DataCollection_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
            QueueRedraw();

        private void QueueRedraw()
        {
            if (_redrawQueued)
            {
                return;
            }

            _redrawQueued = true;
            Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() =>
            {
                _redrawQueued = false;
                Redraw();
            }));
        }

        #region Coordinate Helpers

        private double GetTrackPixelLength()
        {
            return BASE_LINE_PX * ViewModel.ZoomLevel;
        }

        private double MetersToPixels(double meters)
        {
            double hatLength = ViewModel.Data.HatUzunlugu > 0
                ? ViewModel.Data.HatUzunlugu
                : 15394;
            return meters * GetTrackPixelLength() / hatLength;
        }

        private double KmToX(double km)
        {
            double hat = ViewModel.Data.HatUzunlugu > 0 ? ViewModel.Data.HatUzunlugu : 15394;
            return MARGIN_L + (km / hat * GetTrackPixelLength());
        }

        private double XToKm(double x)
        {
            double hat = ViewModel.Data.HatUzunlugu > 0 ? ViewModel.Data.HatUzunlugu : 15394;
            double len = GetTrackPixelLength();
            if (len <= 0) return 0;
            double km = (x - MARGIN_L) / len * hat;
            return Math.Max(0, Math.Min(hat, km));
        }

        private double GetTrackY(double positionM, string track)
        {
            double elevation = 0;
            if (_trackElevationProfile.Count > 1)
            {
                int low = 0;
                int high = _trackElevationProfile.Count - 1;
                while (low + 1 < high)
                {
                    int middle = low + (high - low) / 2;
                    if (_trackElevationProfile[middle].Position <= positionM)
                    {
                        low = middle;
                    }
                    else
                    {
                        high = middle;
                    }
                }

                var previous = _trackElevationProfile[low];
                var next = _trackElevationProfile[high];
                double ratio = (positionM - previous.Position) /
                    (next.Position - previous.Position);
                double previousElevation = track == "H1"
                    ? previous.H1Elevation
                    : previous.H2Elevation;
                double nextElevation = track == "H1"
                    ? next.H1Elevation
                    : next.H2Elevation;
                elevation = previousElevation + (nextElevation - previousElevation) * ratio;
            }

            double startingElevation = track == "H1"
                ? _trackElevationProfile[0].H1Elevation
                : _trackElevationProfile[0].H2Elevation;
            return (track == "H1" ? H1_Y : H2_Y) -
                MetersToPixels(elevation - startingElevation);
        }

        private void BuildTrackElevationProfile()
        {
            double lineLength = ViewModel.Data.HatUzunlugu > 0
                ? ViewModel.Data.HatUzunlugu
                : 15394;
            IEnumerable<HatEgimi> gradients = ViewModel.Data.HatEgimleri;
            if (_pendingItem is HatEgimi pendingGradient)
            {
                gradients = gradients.Append(pendingGradient);
            }

            HatEgimi[] validGradients = gradients
                .Where(gradient =>
                    gradient.Bitis > gradient.Baslangic &&
                    gradient.HatTipi is "H1" or "H2")
                .OrderBy(gradient => gradient.Baslangic)
                .ToArray();
            double[] boundaries = validGradients
                .SelectMany(gradient => new[] { gradient.Baslangic, gradient.Bitis })
                .Append(0)
                .Append(lineLength)
                .Where(position => position >= 0 && position <= lineLength)
                .Distinct()
                .OrderBy(position => position)
                .ToArray();

            _trackElevationProfile =
                new List<(double Position, double H1Elevation, double H2Elevation)>(boundaries.Length);
            double h1Elevation = 0;
            double h2Elevation = 0;
            _trackElevationProfile.Add((boundaries[0], h1Elevation, h2Elevation));
            for (int i = 1; i < boundaries.Length; i++)
            {
                double start = boundaries[i - 1];
                double end = boundaries[i];
                double midpoint = (start + end) / 2;
                double h1Grade = GetGradeAt(validGradients, "H1", midpoint);
                double h2Grade = GetGradeAt(validGradients, "H2", midpoint);
                h1Elevation += (end - start) * h1Grade / 100.0;
                h2Elevation += (end - start) * h2Grade / 100.0;
                _trackElevationProfile.Add((end, h1Elevation, h2Elevation));
            }
        }

        private static double GetGradeAt(
            HatEgimi[] gradients,
            string track,
            double positionM)
        {
            HatEgimi? gradient = gradients.FirstOrDefault(item =>
                item.HatTipi == track &&
                positionM >= item.Baslangic &&
                positionM < item.Bitis);
            return gradient?.EgimYuzdesi ?? 0;
        }

        private string GetNearestTrack(double x, double y)
        {
            double positionM = XToKm(x);
            return Math.Abs(y - GetTrackY(positionM, "H1")) <=
                   Math.Abs(y - GetTrackY(positionM, "H2"))
                ? "H1"
                : "H2";
        }

        #endregion

        #region Canvas Rendering

        public void Redraw()
        {
            TrackCanvas.Children.Clear();
            _trainVisuals.Clear();
            _substationVisuals.Clear();
            _catenarySectionVisuals.Clear();
            _h1Line = null;
            _h2Line = null;

            double hat = ViewModel.Data.HatUzunlugu > 0 ? ViewModel.Data.HatUzunlugu : 15394;
            double trackPx = GetTrackPixelLength();
            double totalWidth = MARGIN_L + trackPx + MARGIN_R;

            TrackCanvas.Width = totalWidth;
            BuildTrackElevationProfile();

            double xs = MARGIN_L;
            double xe = MARGIN_L + trackPx;

            DrawRulerAndGrid(xs, xe, hat);
            DrawKatenerSeksiyonlari();
            DrawTrackLines(xs, xe);
            DrawRegions();
            DrawRayParalellemeleri();
            DrawSeksiyonAyiricilar();
            DrawIstasyonlar();
            DrawTrafoMerkezleri();
            DrawPendingPreview();
            DrawTrenler();
        }

        private void DrawPendingPreview()
        {
            if (_pendingItem == null)
            {
                return;
            }

            double x1;
            double x2;
            string track;
            switch (_pendingItem)
            {
                case HizLimiti speed:
                    x1 = KmToX(speed.Baslangic);
                    x2 = KmToX(speed.Bitis);
                    track = speed.HatTipi;
                    AddPreviewLine(x1, x2, track == "H1" ? H1_Y - 50 : H2_Y + 51);
                    break;
                case HatEgimi grade:
                    x1 = KmToX(grade.Baslangic);
                    x2 = KmToX(grade.Bitis);
                    track = grade.HatTipi;
                    double gradeCenterY = GetTrackY(
                        (grade.Baslangic + grade.Bitis) / 2,
                        track);
                    var gradePreview = new Rectangle
                    {
                        Width = Math.Max(12, x2 - x1),
                        Height = 18,
                        Fill = new SolidColorBrush(Color.FromArgb(45, 250, 204, 21)),
                        Stroke = Brushes.Yellow,
                        StrokeThickness = 2,
                        StrokeDashArray = new DoubleCollection { 5, 3 },
                        IsHitTestVisible = false
                    };
                    Canvas.SetLeft(gradePreview, x1);
                    Canvas.SetTop(gradePreview, gradeCenterY + (track == "H1" ? -34 : 24));
                    TrackCanvas.Children.Add(gradePreview);
                    break;
                case HatKurbu curve:
                    {
                        var curvePreview = new Polyline
                        {
                            Stroke = Brushes.Yellow,
                            StrokeThickness = 4,
                            StrokeDashArray = new DoubleCollection { 6, 3 },
                            IsHitTestVisible = false
                        };
                        double stepM = Math.Max(10, (curve.Bitis - curve.Baslangic) / 32);
                        for (double position = curve.Baslangic; position < curve.Bitis; position += stepM)
                        {
                            curvePreview.Points.Add(new Point(KmToX(position), GetTrackY(position, curve.HatTipi)));
                        }
                        curvePreview.Points.Add(new Point(KmToX(curve.Bitis), GetTrackY(curve.Bitis, curve.HatTipi)));
                        TrackCanvas.Children.Add(curvePreview);
                    }
                    break;
                case Istasyon station:
                    AddPointPreview(station.H1OrtaNokta);
                    break;
                case TrafoMerkezi substation:
                    AddPointPreview(substation.DilasKonumuH1);
                    break;
                case RayParalellemesi parallel:
                    double px = KmToX(parallel.H1BaglantiKm);
                    var parallelPreview = new Line
                    {
                        X1 = px,
                        X2 = px,
                        Y1 = GetTrackY(parallel.H1BaglantiKm, "H1"),
                        Y2 = GetTrackY(parallel.H2BaglantiKm, "H2"),
                        Stroke = Brushes.Yellow,
                        StrokeThickness = 3,
                        StrokeDashArray = new DoubleCollection { 5, 3 },
                        IsHitTestVisible = false
                    };
                    TrackCanvas.Children.Add(parallelPreview);
                    break;
            }

            void AddPreviewLine(double startX, double endX, double y)
            {
                var line = new Line
                {
                    X1 = startX,
                    X2 = endX,
                    Y1 = y,
                    Y2 = y,
                    Stroke = Brushes.Yellow,
                    StrokeThickness = 4,
                    StrokeDashArray = new DoubleCollection { 6, 3 },
                    IsHitTestVisible = false
                };
                TrackCanvas.Children.Add(line);
            }

            void AddPointPreview(double position)
            {
                double x = KmToX(position);
                var marker = new Ellipse
                {
                    Width = 24,
                    Height = 24,
                    Fill = new SolidColorBrush(Color.FromArgb(60, 250, 204, 21)),
                    Stroke = Brushes.Yellow,
                    StrokeThickness = 3,
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(marker, x - 12);
                Canvas.SetTop(marker, GetTrackY(position, "H1") - 12);
                TrackCanvas.Children.Add(marker);
            }
        }

        private void DrawRulerAndGrid(double xs, double xe, double hat)
        {
            double step = hat switch
            {
                <= 3000 => 250,
                <= 10000 => 500,
                <= 25000 => 1000,
                _ => 2000
            };

            for (double km = 0; km <= hat; km += step)
            {
                double x = KmToX(km);

                // Grid line
                var gridLine = new Line
                {
                    X1 = x,
                    Y1 = 36,
                    X2 = x,
                    Y2 = 420,
                    Stroke = new SolidColorBrush(Color.FromArgb(25, 255, 255, 255)),
                    StrokeThickness = 1,
                    StrokeDashArray = new DoubleCollection { 2, 6 }
                };
                TrackCanvas.Children.Add(gridLine);

                // Ruler tick top
                var tick = new Line
                {
                    X1 = x,
                    Y1 = 56,
                    X2 = x,
                    Y2 = 68,
                    Stroke = new SolidColorBrush(Color.FromArgb(160, 203, 213, 225)),
                    StrokeThickness = 1.5
                };
                TrackCanvas.Children.Add(tick);

                // Label
                string label = km >= 1000 ? $"{km / 1000:0.#} km" : $"{km:0} m";
                var txt = new TextBlock
                {
                    Text = label,
                    Foreground = new SolidColorBrush(Color.FromRgb(203, 213, 225)),
                    FontSize = 11.5,
                    FontWeight = FontWeights.SemiBold
                };
                Canvas.SetLeft(txt, x - 20);
                Canvas.SetTop(txt, 32);
                TrackCanvas.Children.Add(txt);
            }
        }

        private void DrawKatenerSeksiyonlari()
        {
            Color[] sectionColors = new[]
            {
                Color.FromRgb(99, 102, 241),  // S1: Indigo
                Color.FromRgb(14, 165, 233),  // S2: Sky
                Color.FromRgb(16, 185, 129),  // S3: Emerald
                Color.FromRgb(245, 158, 11),  // S4: Amber
                Color.FromRgb(168, 85, 247),  // S5: Purple
                Color.FromRgb(244, 63, 94),   // S6: Rose
                Color.FromRgb(6, 182, 212)    // S7: Cyan
            };

            // 1. ÜST ŞERİT: 7 ADET ANA BESLEME SEKSİYONU (Seksiyon 1 .. Seksiyon 7)
            for (int i = 0; i < ViewModel.Data.KatenerSeksiyonlari.Count; i++)
            {
                var sek = ViewModel.Data.KatenerSeksiyonlari[i];
                double x1 = KmToX(sek.BaslangicKm);
                double x2 = KmToX(sek.BitisKm);
                double w = Math.Max(12, x2 - x1);
                bool isSelected = ViewModel.SelectedItem == sek;
                Color col = sectionColors[i % sectionColors.Length];

                var banner = new Border
                {
                    Width = w,
                    Height = 24,
                    Background = new SolidColorBrush(Color.FromArgb(isSelected ? (byte)160 : (byte)55, col.R, col.G, col.B)),
                    BorderBrush = new SolidColorBrush(isSelected ? Colors.White : Color.FromArgb(190, col.R, col.G, col.B)),
                    BorderThickness = new Thickness(isSelected ? 2 : 1),
                    CornerRadius = new CornerRadius(4),
                    Tag = sek,
                    ToolTip = CreateCalculationToolTip(BuildTrackElectricalTooltip(
                        sek.HatTipi,
                        sek.BaslangicKm,
                        sek.BitisKm,
                        $"Katener seksiyonu: {sek.Ad}",
                        sek.BesleyenTrafolar))
                };

                var sp = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(6, 0, 6, 0)
                };

                sp.Children.Add(new TextBlock
                {
                    Text = $"⚡ {sek.Ad} ({sek.BesleyenTrafolar})",
                    FontSize = 11,
                    FontWeight = FontWeights.Bold,
                    Foreground = new SolidColorBrush(isSelected ? Colors.White : col),
                    VerticalAlignment = VerticalAlignment.Center
                });

                if (sek.AnlikToplamGucKw > 0)
                {
                    sp.Children.Add(new TextBlock
                    {
                        Text = $" • {sek.AnlikToplamGucKw:0} kW",
                        FontSize = 10.5,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = new SolidColorBrush(Color.FromRgb(250, 204, 21)),
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(4, 0, 0, 0)
                    });
                }

                banner.Child = sp;
                AttachItemEvents(banner, sek);
                _catenarySectionVisuals[sek] = banner;
                Canvas.SetLeft(banner, x1);
                Canvas.SetTop(banner, 134);
                TrackCanvas.Children.Add(banner);
            }

            // KatenerEtap rendering block removed
        }

        private void DrawSeksiyonAyiricilar()
        {
            for (int i = 0; i < ViewModel.Data.SeksiyonAyiricilar.Count; i++)
            {
                var ayirici = ViewModel.Data.SeksiyonAyiricilar[i];
                double x = KmToX(ayirici.Konum);
                bool isSelected = ViewModel.SelectedItem == ayirici;

                string isolatorTooltip = string.Join(Environment.NewLine, new[]
                {
                    $"⫽ Seksiyon Ayırıcı: {ayirici.Ad}",
                    "──────────────────────────────────────────────────",
                    $"  • Hat Konumu: {ayirici.Konum:0} m (KM {ayirici.Konum / 1000.0:0.000})",
                    $"  • Ayırıcı Tipi: {ayirici.Tip}",
                    $"  • Açıklama: {ayirici.Aciklama}",
                    "  • İşlev: Katener besleme bölgelerini elektriksel olarak birbirinden ayırır veya arıza/bakım durumunda hatları birleştirir."
                });

                // Hatları kesen izole overlap ayırıcı çizgisi
                var isolatorLine = new Line
                {
                    X1 = x,
                    Y1 = GetTrackY(ayirici.Konum, "H1") - 40,
                    X2 = x,
                    Y2 = GetTrackY(ayirici.Konum, "H2") + 40,
                    Stroke = new SolidColorBrush(isSelected ? Colors.White : Color.FromRgb(167, 139, 250)),
                    StrokeThickness = isSelected ? 2.5 : 1.5,
                    StrokeDashArray = new DoubleCollection { 3, 2 },
                    Tag = ayirici,
                    ToolTip = CreateCalculationToolTip(isolatorTooltip)
                };
                AttachItemEvents(isolatorLine, ayirici);
                TrackCanvas.Children.Add(isolatorLine);

                // Ayırıcı simge rozeti (⫽)
                var badge = new Border
                {
                    Width = 26,
                    Height = 18,
                    Background = new SolidColorBrush(isSelected ? Color.FromRgb(139, 92, 246) : Color.FromArgb(230, 46, 16, 101)),
                    BorderBrush = new SolidColorBrush(isSelected ? Colors.White : Color.FromRgb(167, 139, 250)),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(3),
                    Tag = ayirici,
                    ToolTip = CreateCalculationToolTip(isolatorTooltip)
                };

                badge.Child = new TextBlock
                {
                    Text = "⫽",
                    FontSize = 11,
                    FontWeight = FontWeights.Bold,
                    Foreground = isSelected ? Brushes.White : new SolidColorBrush(Color.FromRgb(221, 214, 254)),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };

                AttachItemEvents(badge, ayirici);
                Canvas.SetLeft(badge, x - 13);
                Canvas.SetTop(
                    badge,
                    (GetTrackY(ayirici.Konum, "H1") + GetTrackY(ayirici.Konum, "H2")) / 2 - 9);
                TrackCanvas.Children.Add(badge);
            }
        }

        private void DrawRegions()
        {
            List<List<(double Start, double End)>> h1LabelLanes = new();
            List<List<(double Start, double End)>> h2LabelLanes = new();

            for (int i = 0; i < ViewModel.Data.HizLimitleri.Count; i++)
            {
                var hiz = ViewModel.Data.HizLimitleri[i];
                double lineOffset = hiz.HatTipi == "H1" ? -8 : 8;

                string speedTooltip = string.Join(Environment.NewLine, new[]
                {
                    $"⚡ Hız Sınırı Bölgesi ({hiz.HatTipi})",
                    "──────────────────────────────────────────────────",
                    $"  • Azami İzin Verilen Hız: {hiz.Limit:0} km/h",
                    $"  • Başlangıç Noktası: {hiz.Baslangic:0} m (KM {hiz.Baslangic / 1000.0:0.000})",
                    $"  • Bitiş Noktası: {hiz.Bitis:0} m (KM {hiz.Bitis / 1000.0:0.000})",
                    $"  • Bölge Uzunluğu: {Math.Abs(hiz.Bitis - hiz.Baslangic):0} m",
                    $"  • Geçerli Olduğu Hat: {hiz.HatTipi} ({(hiz.HatTipi == "H1" ? "Darıca → Depo yönü" : "Depo → Darıca yönü")})"
                });

                var line = new Polyline
                {
                    Stroke = new SolidColorBrush(Color.FromRgb(56, 189, 248)),
                    StrokeThickness = 1.5,
                    Opacity = 0.75,
                    StrokeDashArray = new DoubleCollection { 3, 3 },
                    Tag = hiz,
                    ToolTip = CreateCalculationToolTip(speedTooltip)
                };
                AddRegionPathPoints(line, hiz.Baslangic, hiz.Bitis, hiz.HatTipi, lineOffset);
                AttachItemEvents(line, hiz);
                TrackCanvas.Children.Add(line);

                double middlePosition = (hiz.Baslangic + hiz.Bitis) / 2;
                double labelWidth = 108;
                if (!ShouldShowRegionLabel(hiz.Baslangic, hiz.Bitis, labelWidth, hiz))
                {
                    continue;
                }

                var badge = CreateRegionLabel(
                    $"HIZ {hiz.Limit:0} km/h",
                    Color.FromRgb(14, 116, 144),
                    hiz,
                    labelWidth,
                    speedTooltip);
                AttachItemEvents(badge, hiz);
                double labelX = KmToX(middlePosition);
                int lane = AllocateAnnotationLane(
                    hiz.HatTipi == "H1" ? h1LabelLanes : h2LabelLanes,
                    labelX - labelWidth / 2,
                    labelX + labelWidth / 2);
                Canvas.SetLeft(badge, labelX - labelWidth / 2);
                Canvas.SetTop(badge, GetAnnotationTop(middlePosition, hiz.HatTipi, lane));
                TrackCanvas.Children.Add(badge);
            }

            for (int i = 0; i < ViewModel.Data.HatEgimleri.Count; i++)
            {
                var egim = ViewModel.Data.HatEgimleri[i];
                if (Math.Abs(egim.EgimYuzdesi) < 0.0001)
                {
                    continue;
                }

                bool isUp = egim.EgimYuzdesi > 0;
                bool isDown = egim.EgimYuzdesi < 0;
                Color colBorder = isUp ? Color.FromRgb(248, 113, 113) : (isDown ? Color.FromRgb(52, 211, 153) : Color.FromRgb(148, 163, 184));
                string gradeProfile = egim.EgimYuzdesi > 0 ? "↗ Tırmanış (Yokuş Yukarı)" : (egim.EgimYuzdesi < 0 ? "↘ İniş (Yokuş Aşağı)" : "➡ Düz Hat");

                string slopeTooltip = string.Join(Environment.NewLine, new[]
                {
                    $"📐 Hat Eğim Bölgesi ({egim.HatTipi})",
                    "──────────────────────────────────────────────────",
                    $"  • Eğim Oranı: %{Math.Abs(egim.EgimYuzdesi):0.##} ({egim.AciDerece:0.##}°)",
                    $"  • Eğim Profili: {gradeProfile}",
                    $"  • Başlangıç Noktası: {egim.Baslangic:0} m (KM {egim.Baslangic / 1000.0:0.000})",
                    $"  • Bitiş Noktası: {egim.Bitis:0} m (KM {egim.Bitis / 1000.0:0.000})",
                    $"  • Eğim Bölgesi Uzunluğu: {egim.Uzunluk:0} m",
                    $"  • Geçerli Olduğu Hat: {egim.HatTipi} ({(egim.HatTipi == "H1" ? "Darıca → Depo yönü" : "Depo → Darıca yönü")})"
                });

                var slopePath = new Polyline
                {
                    Stroke = new SolidColorBrush(colBorder),
                    StrokeThickness = 3,
                    Opacity = 0.48,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    Tag = egim,
                    ToolTip = CreateCalculationToolTip(slopeTooltip)
                };
                AddRegionPathPoints(slopePath, egim.Baslangic, egim.Bitis, egim.HatTipi, 0);
                AttachItemEvents(slopePath, egim);
                TrackCanvas.Children.Add(slopePath);

                string arrowSymbol = isUp ? "↗" : (isDown ? "↘" : "➡");
                double middlePosition = (egim.Baslangic + egim.Bitis) / 2;
                double labelWidth = 120;
                if (!ShouldShowRegionLabel(egim.Baslangic, egim.Bitis, labelWidth, egim))
                {
                    continue;
                }

                var label = CreateRegionLabel(
                    $"EĞİM {arrowSymbol} %{Math.Abs(egim.EgimYuzdesi):0.#}",
                    isUp ? Color.FromRgb(153, 27, 27) : Color.FromRgb(6, 95, 70),
                    egim,
                    labelWidth,
                    slopeTooltip);
                AttachItemEvents(label, egim);
                double labelX = KmToX(middlePosition);
                int lane = AllocateAnnotationLane(
                    egim.HatTipi == "H1" ? h1LabelLanes : h2LabelLanes,
                    labelX - labelWidth / 2,
                    labelX + labelWidth / 2);
                Canvas.SetLeft(label, labelX - labelWidth / 2);
                Canvas.SetTop(label, GetAnnotationTop(middlePosition, egim.HatTipi, lane));
                TrackCanvas.Children.Add(label);
            }

            for (int i = 0; i < ViewModel.Data.HatKurplari.Count; i++)
            {
                var kurp = ViewModel.Data.HatKurplari[i];
                double lineLength = ViewModel.Data.HatUzunlugu > 0
                    ? ViewModel.Data.HatUzunlugu
                    : 15394;
                double curveStart = Math.Clamp(kurp.Baslangic, 0, lineLength);
                double curveEnd = Math.Clamp(kurp.Bitis, 0, lineLength);
                if (curveEnd <= curveStart)
                {
                    continue;
                }
                double x1 = KmToX(curveStart);
                double x2 = KmToX(curveEnd);
                Color curveColor = kurp.HatTipi == "H1"
                    ? Color.FromRgb(178, 126, 194)
                    : Color.FromRgb(197, 161, 82);

                string curveDir = kurp.Yon == "Belirsiz" ? "Standart Hat Kurp Dönüşü" : $"{kurp.Yon} Yönlü Dönüş";
                string curveTooltip = string.Join(Environment.NewLine, new[]
                {
                    $"↪ Demiryolu Hat Kurbu ({kurp.HatTipi})",
                    "──────────────────────────────────────────────────",
                    $"  • Kurp Yarıçapı: R = {kurp.Yaricap:0} m",
                    $"  • Dönüş Yönü: {curveDir}",
                    $"  • Başlangıç Konumu: {curveStart:0} m (KM {curveStart / 1000.0:0.000})",
                    $"  • Bitiş Konumu: {curveEnd:0} m (KM {curveEnd / 1000.0:0.000})",
                    $"  • Kurp Uzunluğu: {Math.Abs(curveEnd - curveStart):0} m",
                    $"  • Geçerli Olduğu Hat: {kurp.HatTipi} ({(kurp.HatTipi == "H1" ? "Darıca → Depo yönü" : "Depo → Darıca yönü")})"
                });

                string track = kurp.HatTipi;
                var curveHighlight = new Polyline
                {
                    Stroke = new SolidColorBrush(curveColor),
                    StrokeThickness = 8,
                    Opacity = 1,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    Tag = kurp,
                    ToolTip = CreateCalculationToolTip(curveTooltip)
                };
                double stepM = Math.Max(10, (curveEnd - curveStart) / 32);
                for (double position = curveStart; position < curveEnd; position += stepM)
                {
                    curveHighlight.Points.Add(new Point(KmToX(position), GetTrackY(position, track)));
                }
                curveHighlight.Points.Add(new Point(x2, GetTrackY(curveEnd, track)));
                AttachItemEvents(curveHighlight, kurp);
                TrackCanvas.Children.Add(curveHighlight);
                AddCurveBoundary(x1, curveStart, curveColor, kurp);
                AddCurveBoundary(x2, curveEnd, curveColor, kurp);

                double middlePosition = (curveStart + curveEnd) / 2;
                double labelWidth = 172;
                if (!ShouldShowRegionLabel(kurp.Baslangic, kurp.Bitis, labelWidth, kurp))
                {
                    continue;
                }

                var curveLabel = CreateRegionLabel(
                    $"KURP {curveStart:0}–{curveEnd:0} m | R{kurp.Yaricap:0}m",
                    track == "H1"
                        ? Color.FromRgb(79, 48, 88)
                        : Color.FromRgb(92, 75, 38),
                    kurp,
                    labelWidth,
                    curveTooltip);
                AttachItemEvents(curveLabel, kurp);
                double labelX = KmToX(middlePosition);
                int lane = AllocateAnnotationLane(
                    track == "H1" ? h1LabelLanes : h2LabelLanes,
                    labelX - labelWidth / 2,
                    labelX + labelWidth / 2);
                Canvas.SetLeft(curveLabel, labelX - labelWidth / 2);
                Canvas.SetTop(curveLabel, GetAnnotationTop(middlePosition, track, lane));
                TrackCanvas.Children.Add(curveLabel);
            }

            void AddCurveBoundary(double x, double positionM, Color color, HatKurbu curve)
            {
                double railY = GetTrackY(positionM, curve.HatTipi);
                var boundary = new Line
                {
                    X1 = x + 1,
                    X2 = x + 1,
                    Y1 = railY - 9,
                    Y2 = railY + 9,
                    Stroke = new SolidColorBrush(color),
                    StrokeThickness = 3,
                    Tag = curve,
                    ToolTip = tooltipFor(curve)
                };
                AttachItemEvents(boundary, curve);
                TrackCanvas.Children.Add(boundary);

                static ToolTip tooltipFor(HatKurbu item) =>
                    CreateCalculationToolTip(string.Join(Environment.NewLine, new[]
                    {
                        $"↪ Kurp Sınır Noktası ({item.HatTipi})",
                        "──────────────────────────────────────────────────",
                        $"  • Konum Aralığı: {item.Baslangic:0}–{item.Bitis:0} m (KM {item.Baslangic / 1000.0:0.000} – {item.Bitis / 1000.0:0.000})",
                        $"  • İlgili Hat: {item.HatTipi}",
                        $"  • Kurp Yarıçapı: R = {item.Yaricap:0} m"
                    }));
            }
        }

        private Border CreateRegionLabel(
            string text,
            Color background,
            object item,
            double width,
            string? toolTip = null)
        {
            var label = new Border
            {
                Width = width,
                Height = 22,
                Padding = new Thickness(6, 2, 6, 2),
                Background = new SolidColorBrush(Color.FromArgb(245, background.R, background.G, background.B)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(203, 213, 225)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Tag = item,
                ToolTip = toolTip != null ? CreateCalculationToolTip(toolTip) : null,
                Child = new TextBlock
                {
                    Text = text,
                    FontSize = 10.5,
                    FontWeight = FontWeights.Bold,
                    Foreground = Brushes.White,
                    TextAlignment = TextAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis
                }
            };
            Panel.SetZIndex(label, 20);
            return label;
        }

        private static int AllocateAnnotationLane(
            List<List<(double Start, double End)>> lanes,
            double start,
            double end)
        {
            const double spacing = 8;
            for (int laneIndex = 0; laneIndex < lanes.Count; laneIndex++)
            {
                if (lanes[laneIndex].All(interval =>
                    end + spacing <= interval.Start || start >= interval.End + spacing))
                {
                    lanes[laneIndex].Add((start, end));
                    return laneIndex;
                }
            }

            lanes.Add(new List<(double Start, double End)> { (start, end) });
            return lanes.Count - 1;
        }

        private double GetAnnotationTop(double positionM, string track, int lane)
        {
            double y = GetTrackY(positionM, track);
            return track == "H1"
                ? y - 30 - lane * 24
                : y + 10 + lane * 24;
        }

        private bool ShouldShowRegionLabel(
            double startM,
            double endM,
            double labelWidth,
            object item)
        {
            return ViewModel.SelectedItem == item ||
                   KmToX(endM) - KmToX(startM) >= labelWidth + 12;
        }

        private void AddRegionPathPoints(
            Polyline path,
            double startM,
            double endM,
            string track,
            double verticalOffset)
        {
            double stepM = Math.Max(10, (endM - startM) / 64);
            for (double position = startM; position < endM; position += stepM)
            {
                path.Points.Add(new Point(
                    KmToX(position),
                    GetTrackY(position, track) + verticalOffset));
            }

            path.Points.Add(new Point(
                KmToX(endM),
                GetTrackY(endM, track) + verticalOffset));
        }

        private string BuildTrainElectricalTooltip(TrenKonumu train)
        {
            double voltageV = train.KatenerGerilimiV;
            double pantographPowerKw = train.AnlikPantografGucuKw;
            double tractionPowerKw = train.CekilenGucKw;
            double auxiliaryPowerKw = SimulationFormulas.AuxiliaryPowerKw(
                ViewModel.Data.Tren.YardimciGuc > 0 ? ViewModel.Data.Tren.YardimciGuc : 300.0,
                ViewModel.Data.Tren.YardimciGucKullanimOrani);

            string lineDescription = train.HatTipi == "H1" ? "H1 (Darıca → Depo yönü)" : "H2 (Depo → Darıca yönü)";
            string directionSymbol = train.Yon == "ileri" ? "İleri ➔" : "Geri ⬅";
            string brakeDescription = ExplainBrakeState(train);
            string feedsSummary = BuildFriendlyPantographFeeds(train);

            return string.Join(Environment.NewLine, new[]
            {
                $"🚆 Tren Bilgileri: {train.TrenAdi} (Set No: #{train.Id})",
                "──────────────────────────────────────────────────",
                "Genel İşletim Bilgileri:",
                $"  • Hat: {lineDescription}",
                $"  • Konum: {train.Konum:0} m (KM {train.Konum / 1000.0:0.000})",
                $"  • Seyir Hızı: {train.AnlikHiz:0.0} km/h (İvme: {train.Ivme:+0.00;-0.00;0.00} m/s²)",
                $"  • Hareket Yönü: {directionSymbol}",
                $"  • İşletim Durumu: {train.IsletimDurumu} ({train.Durum})",
                $"  • Bir Sonraki İstasyon: {train.SonrakiIstasyon} ({train.SonrakiIstasyonMesafe:0} m mesafe)",
                "",
                "Elektriksel Güç ve Akım Değerleri:",
                $"  • Katener Gerilimi: {voltageV:0.0} V",
                $"  • Pantograf Net Gücü: {FormatSafeNumber(pantographPowerKw)} kW",
                $"  • Pantograf Akımı: {FormatSafeNumber(train.AnlikPantografAkimiA)} A",
                $"  • Rejeneratif Akım (Üretim): {FormatSafeNumber(train.AnlikRejeneratifAkimiA)} A",
                $"  • Cer Motoru Gücü: {FormatSafeNumber(tractionPowerKw)} kW",
                $"  • Motor Akımı (Çekiş/Fren): {FormatSafeNumber(train.CekilenAkimA)} A",
                $"  • Yardımcı Sistem Gücü: {FormatSafeNumber(auxiliaryPowerKw)} kW (İklimlendirme ve aydınlatma)",
                "",
                "Kuvvet ve Fren Durumu:",
                $"  • Uygulanan Çekiş Kuvveti: {train.AnlikCekisKuvvetiKn:0.0} kN",
                $"  • Rejeneratif Fren Kuvveti: {train.AnlikRejeneratifFrenKuvvetiKn:0.0} kN",
                $"  • Frenleme Modu: {brakeDescription}",
                "",
                "Enerji Besleme ve Standart Uyumu:",
                $"  • Besleme Kaynakları: {feedsSummary}",
                $"  • Standart Limit Durumu: {train.LimitStatus}"
            });
        }

        private static string FormatSafeNumber(double value, string format = "0.0")
        {
            if (Math.Abs(value) < 0.05) return "0.0";
            return value.ToString(format);
        }

        private static string ExplainBrakeState(TrenKonumu train)
        {
            if (train.IsletimDurumu == "MEKANİK FREN")
            {
                return "Mekanik sürtünmeli fren aktif (Düşük hız duruş bölgesi)";
            }

            if (train.IsletimDurumu.StartsWith("REJENERATİF FREN", StringComparison.Ordinal))
            {
                return "Rejeneratif fren devrede (Geri kazanılan enerji katener hattına aktarılıyor)";
            }

            if (train.IsletimDurumu == "MOTOR FRENİ")
            {
                return "Elektrik motor freni aktif";
            }

            return "Aktif frenleme yok (Normal seyir veya çekiş modunda)";
        }

        private string BuildFriendlyPantographFeeds(TrenKonumu train)
        {
            var feeds = GetPantographFeedsForTooltip(train);
            if (feeds.Length == 0)
            {
                return "Aktif besleme menzilinde trafo merkezi bulunmuyor";
            }

            return string.Join(", ", feeds.Select(f =>
                $"{f.Substation.Ad} ({f.DistanceM:0} m, %{f.Weight * 100:0.0} yük payı)"));
        }

        private string BuildSubstationElectricalTooltip(TrafoMerkezi substation)
        {
            double ratedRectifierPowerKw = ViewModel.Data.CerKatener.DogrultucuGucu > 0
                ? ViewModel.Data.CerKatener.DogrultucuGucu
                : 3000;
            double ratedTransformerPowerKva = ViewModel.Data.CerKatener.TrafoGucu > 0
                ? ViewModel.Data.CerKatener.TrafoGucu
                : 3300;
            double primaryVoltageKv = ViewModel.Data.CerKatener.TrafoPrimerGerilimiKv;

            bool isTripped = substation.DcKesiciAcik || substation.Durum == "DC KESİCİ AÇILDI";
            string currentFlowNote = isTripped
                ? "DC KESİCİ AÇILDI - Besleme kesildi"
                : (substation.AnlikAkimA >= 0
                    ? "Katener hattına enerji sağlanıyor"
                    : "Hattan rejeneratif enerji geri alınıyor");

            var lines = new List<string>
            {
                isTripped ? $"🚨 Trafo Merkezi: {substation.Ad} [DC KESİCİ AÇILDI!]" : $"⚡ Trafo Merkezi: {substation.Ad}",
                "──────────────────────────────────────────────────"
            };

            if (isTripped)
            {
                lines.Add("⚠️ DC KESİCİ KORUMA DURUMU:");
                lines.Add($"  • Koruma Açma Nedeni: {substation.DcKesiciAcmaNedeni}");
                lines.Add($"  • Açma Zamanı: {substation.DcKesiciAcmaZamaniS:0.0} s");
                lines.Add("  • Besleme Durumu: HAT BESLEMESİ KESİLDİ");
                lines.Add("  • Yük Aktarımı: Diğer aktif trafo merkezleri hattı besliyor");
                lines.Add("");
            }

            lines.AddRange(new[]
            {
                "Tesis ve İşletim Bilgileri:",
                $"  • Hat Konumu: H1: {substation.DilasKonumuH1:0} m | H2: {substation.DilasKonumuH2:0} m (KM {substation.DilasKonumuH1 / 1000.0:0.000})",
                $"  • İlgili İstasyon: {substation.Istasyon}",
                $"  • Tesis İşletme Durumu: {substation.Durum}",
                $"  • Beslediği Aktif Tren Sayısı: {substation.BeslenenTrenSayisi} adet",
                $"  • Standart Güvenlik Durumu: {substation.LimitStatus}",
                "",
                "DC Cer Çıkış Değerleri:",
                $"  • DC Bara Gerilimi: {FormatSafeNumber(substation.AnlikGerilimV)} V",
                $"  • Çıkış Cer Akımı: {FormatSafeNumber(substation.AnlikDogrultucuAkimiA)} A ({currentFlowNote})",
                $"  • Çıkış Cer Gücü: {FormatSafeNumber(substation.AnlikDogrultucuGucKw)} kW",
                $"  • Doğrultucu Yüklenme Oranı: %{FormatSafeNumber(substation.YuklenmeYuzdesi)} (Nominal Kapasite: {ratedRectifierPowerKw:0} kW)",
                $"  • Doğrultucu Köprü Dağılımı: 2 x {FormatSafeNumber(substation.AnlikKopruDogrultucuGucuKw)} kW ({FormatSafeNumber(substation.AnlikKopruDogrultucuAkimiA)} A)",
                "",
                "AC Şebeke Giriş Değerleri:",
                $"  • Şebeke Gerilimi (Primer): {primaryVoltageKv:0.##} kV AC (50 Hz)",
                $"  • AC Aktif Güç Tüketimi: {FormatSafeNumber(substation.AnlikAcGucKw)} kW",
                $"  • AC Görünür Güç: {FormatSafeNumber(substation.AnlikAcGorunurGucKva)} kVA",
                $"  • Çekilen Şebeke Akımı: {FormatSafeNumber(substation.AnlikAcAkimiA)} A",
                $"  • Cer Trafosu Yüklenme Oranı: %{FormatSafeNumber(substation.TrafoYuklenmeYuzdesi)} (Nominal Kapasite: {ratedTransformerPowerKva:0} kVA)"
            });

            return string.Join(Environment.NewLine, lines);
        }

        private string BuildTrackElectricalTooltip(
            string line,
            double? startPositionM,
            double? endPositionM,
            string title,
            string? feedingSubstations = null)
        {
            TrenKonumu[] trains = ViewModel.Data.Trenler
                .Where(train =>
                    train.HatTipi == line &&
                    (!startPositionM.HasValue || train.Konum >= startPositionM.Value) &&
                    (!endPositionM.HasValue || train.Konum <= endPositionM.Value))
                .ToArray();
            double totalPowerKw = SimulationFormulas.TotalPantographPowerKw(trains);
            double totalCurrentA = SimulationFormulas.TotalPantographCurrentA(trains);
            double averageVoltageV = trains.Length > 0
                ? SimulationFormulas.AveragePantographVoltageV(trains)
                : 1500.0;

            string lineDirection = line == "H1" ? "H1 Hattı (Darıca → Depo yönü)" : "H2 Hattı (Depo → Darıca yönü)";
            string rangeText = startPositionM.HasValue && endPositionM.HasValue
                ? $"{startPositionM.Value:0} m – {endPositionM.Value:0} m (KM {startPositionM.Value / 1000.0:0.000} – {endPositionM.Value / 1000.0:0.000})"
                : "Hattın Tamamı (0 m – 15.394 m)";
            string lengthText = startPositionM.HasValue && endPositionM.HasValue
                ? $"{Math.Abs(endPositionM.Value - startPositionM.Value):0} m"
                : "15.394 m";

            string trainsSection = trains.Length == 0
                ? "  • Bu bölgede şu anda seyir halinde tren bulunmamaktadır."
                : string.Join(Environment.NewLine, trains.Select(train =>
                    $"  • {train.TrenAdi}: Konum: {train.Konum:0} m | Hız: {train.AnlikHiz:0.0} km/h | Gerilim: {train.KatenerGerilimiV:0.0} V | Güç: {train.AnlikPantografGucuKw:0.0} kW | Akım: {train.AnlikPantografAkimiA:0.0} A"));

            return string.Join(Environment.NewLine, new[]
            {
                $"🛤 Hat ve Katener Bilgisi: {title} ({line})",
                "──────────────────────────────────────────────────",
                "Bölge ve Hat Kapsamı:",
                $"  • Hat: {lineDirection}",
                $"  • Konum Aralığı: {rangeText}",
                $"  • Bölge Uzunluğu: {lengthText}",
                $"  • Besleme Merkezleri: {(string.IsNullOrWhiteSpace(feedingSubstations) ? "Hat Boyu Trafo Merkezleri" : feedingSubstations)}",
                $"  • Bölgedeki Tren Sayısı: {trains.Length} adet",
                "",
                "Anlık Elektriksel Yük Durumu:",
                $"  • Toplam Pantograf Gücü: {totalPowerKw:0.0} kW",
                $"  • Toplam Hat Akımı: {totalCurrentA:0.0} A",
                $"  • Ortalama Katener Gerilimi: {averageVoltageV:0.0} V",
                "",
                "Bölgedeki Aktif Trenler:",
                trainsSection
            });
        }

        private double CalculatePantographVoltageForTooltip(TrenKonumu train)
        {
            var feeds = GetPantographFeedsForTooltip(train);
            if (feeds.Length == 0)
            {
                return 0;
            }

            double maximumVoltageV = ViewModel.Data.Tren.RegenerativeVoltageCutoffV(
                ViewModel.Data.Tren.MaksGerilim);
            return SimulationFormulas.TrainVoltageV(
                feeds.Select(feed => (
                    feed.Weight,
                    feed.Substation.AnlikGerilimV,
                    feed.LineResistanceOhm)).ToArray(),
                train.AnlikPantografAkimiA,
                maximumVoltageV);
        }

        private (TrafoMerkezi Substation, double Weight, double DistanceM,
            double SourceResistanceOhm, double LineResistanceOhm)[]
            GetPantographFeedsForTooltip(TrenKonumu train)
        {
            double lineResistanceOhmPerMeter = SimulationFormulas.LineResistanceOhmPerMeter(
                ViewModel.Data.CerKatener.RijitKatenerKmDirenci,
                ViewModel.Data.CerKatener.NormalRayKmDirenci);
            var candidates = ViewModel.Data.TrafoMerkezleri
                .Where(substation => substation.Durum != "DEVRE DIŞI")
                .Select(substation =>
                {
                    double position = train.HatTipi == "H2"
                        ? substation.DilasKonumuH2
                        : substation.DilasKonumuH1;
                    double distanceM = Math.Abs(position - train.Konum);
                    double transformerResistanceMilliOhm = substation.Direnc > 0
                        ? substation.Direnc
                        : ViewModel.Data.CerKatener.TrafoIcDirenci;
                    double sourceResistanceOhm = SimulationFormulas.SourceResistanceOhm(
                        transformerResistanceMilliOhm,
                        substation.FiderKabloDirenci,
                        substation.GeriDonusKabloDirenci);
                    double lineResistanceOhm = SimulationFormulas.LineResistanceOhm(
                        lineResistanceOhmPerMeter,
                        distanceM);
                    return (
                        Substation: substation,
                        DistanceM: distanceM,
                        SourceResistanceOhm: sourceResistanceOhm,
                        LineResistanceOhm: lineResistanceOhm,
                        Conductance: SimulationFormulas.BranchConductance(
                            sourceResistanceOhm,
                            lineResistanceOhm));
                })
                .ToArray();
            double totalConductance = candidates.Sum(feed => feed.Conductance);
            if (totalConductance <= 0)
            {
                return Array.Empty<(TrafoMerkezi, double, double, double, double)>();
            }

            return candidates.Select(feed => (
                feed.Substation,
                SimulationFormulas.FeedWeight(feed.Conductance, totalConductance),
                feed.DistanceM,
                feed.SourceResistanceOhm,
                feed.LineResistanceOhm)).ToArray();
        }

        private static ToolTip CreateCalculationToolTip(string content)
        {
            var tooltip = new ToolTip
            {
                Content = content,
                Background = new SolidColorBrush(Color.FromRgb(20, 24, 39)),
                Foreground = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.FromRgb(71, 85, 105)),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(14, 12, 14, 12),
                Placement = System.Windows.Controls.Primitives.PlacementMode.Mouse
            };
            return tooltip;
        }

        private static void UpdateCalculationToolTipText(ToolTip tooltip, string newContent)
        {
            if (tooltip.Content is string currentStr)
            {
                if (currentStr != newContent)
                {
                    tooltip.Content = newContent;
                }
            }
            else
            {
                tooltip.Content = newContent;
            }
        }

        private void RefreshItemToolTip(FrameworkElement element, object itemData)
        {
            string? newContent = itemData switch
            {
                TrenKonumu train => BuildTrainElectricalTooltip(train),
                TrafoMerkezi tm => BuildSubstationElectricalTooltip(tm),
                KatenerSeksiyonu sek => BuildTrackElectricalTooltip(
                    sek.HatTipi,
                    sek.BaslangicKm,
                    sek.BitisKm,
                    $"Katener seksiyonu: {sek.Ad}",
                    sek.BesleyenTrafolar),
                Istasyon ist => string.Join(Environment.NewLine, new[]
                {
                    $"🚉 Yolcu İstasyonu: {ist.Ad} ({ist.KisaAd})",
                    "──────────────────────────────────────────────────",
                    $"  • İstasyon Konumu: {ist.H1OrtaNokta:0.#} m (KM {ist.H1OrtaNokta / 1000.0:0.000})",
                    $"  • Peron Uzunluğu: {ist.Uzunluk:0} m (H1 ve H2 hatlarında karşılıklı)",
                    $"  • Yaklaşan Trenler: {(string.IsNullOrWhiteSpace(ist.YaklasanTrenler) ? "Şu anda yaklaşan tren bulunmuyor" : ist.YaklasanTrenler)}",
                    "  • İstasyon Yapısı: Çift hatlı, karşılıklı peronlu yolcu istasyonu"
                }),
                _ => null
            };

            if (newContent != null)
            {
                if (element.ToolTip is ToolTip tt)
                {
                    UpdateCalculationToolTipText(tt, newContent);
                }
                else
                {
                    element.ToolTip = CreateCalculationToolTip(newContent);
                }
            }
        }

        private void UpdateSimulationVisuals()
        {
            if (_isDragging) return;

            if (_trainVisuals.Count != ViewModel.Data.Trenler.Count ||
                _substationVisuals.Count != ViewModel.Data.TrafoMerkezleri.Count ||
                TrackCanvas.Children.Count == 0)
            {
                Redraw();
                return;
            }

            // Trenleri güncelle
            for (int i = 0; i < ViewModel.Data.Trenler.Count; i++)
            {
                var tren = ViewModel.Data.Trenler[i];
                if (!_trainVisuals.TryGetValue(tren, out var trainBox))
                {
                    Redraw();
                    return;
                }

                double x = KmToX(tren.Konum);
                double y = GetTrackY(tren.Konum, tren.HatTipi);
                bool isH1 = tren.HatTipi == "H1";
                bool isSelected = ViewModel.SelectedItem == tren;

                Color bodyColor = tren.IsOutOfSpec
                    ? Color.FromRgb(220, 38, 38)
                    : tren.NeedsLimitReview
                        ? Color.FromRgb(245, 158, 11)
                        : isH1
                            ? Color.FromRgb(250, 204, 21)
                            : Color.FromRgb(251, 146, 60);

                double trainLengthPx = MetersToPixels(ViewModel.Data.Tren.TrenUzunlugu);
                double trainSymbolWidth = Math.Max(84, trainLengthPx);
                string arrow = tren.Yon == "ileri" ? "➔" : "⬅";

                trainBox.Width = trainSymbolWidth;
                trainBox.Height = 22;
                trainBox.Background = new SolidColorBrush(bodyColor);
                trainBox.BorderBrush = isSelected
                    ? Brushes.White
                    : tren.IsOutOfSpec
                        ? Brushes.Red
                        : tren.NeedsLimitReview
                            ? Brushes.Orange
                            : Brushes.Black;
                trainBox.BorderThickness = new Thickness(isSelected ? 2.5 : 1);

                if (trainBox.Child is TextBlock tb)
                {
                    tb.Text = $"{tren.TrenAdi} {arrow}";
                    tb.Foreground = tren.IsOutOfSpec
                        ? Brushes.White
                        : new SolidColorBrush(Color.FromRgb(15, 23, 42));
                }

                Canvas.SetLeft(trainBox, x - trainSymbolWidth / 2);
                Canvas.SetTop(trainBox, isH1 ? y - 24 : y + 2);

                if (trainBox.ToolTip is ToolTip tt && tt.IsOpen)
                {
                    UpdateCalculationToolTipText(tt, BuildTrainElectricalTooltip(tren));
                }
            }

            // Trafo merkezlerini güncelle
            for (int i = 0; i < ViewModel.Data.TrafoMerkezleri.Count; i++)
            {
                var tm = ViewModel.Data.TrafoMerkezleri[i];
                if (!_substationVisuals.TryGetValue(tm, out var container))
                {
                    Redraw();
                    return;
                }

                bool isSelected = ViewModel.SelectedItem == tm;
                bool isTripped = tm.DcKesiciAcik || tm.Durum == "DC KESİCİ AÇILDI";
                Color borderColor = isTripped
                    ? Color.FromRgb(255, 0, 51)
                    : tm.IsOutOfSpec
                        ? Color.FromRgb(239, 68, 68)
                        : tm.NeedsLimitReview
                            ? Color.FromRgb(245, 158, 11)
                            : Color.FromRgb(192, 132, 252);
                Color backgroundColor = isTripped
                    ? Color.FromRgb(127, 29, 29)
                    : tm.IsOutOfSpec
                        ? Color.FromRgb(95, 25, 30)
                        : tm.NeedsLimitReview
                            ? Color.FromRgb(92, 54, 18)
                            : Color.FromRgb(28, 20, 45);

                container.Background = new SolidColorBrush(isSelected
                    ? Color.FromArgb(240, 88, 28, 135)
                    : Color.FromArgb(230, backgroundColor.R, backgroundColor.G, backgroundColor.B));
                container.BorderBrush = new SolidColorBrush(isSelected ? Colors.White : borderColor);
                container.BorderThickness = new Thickness(isSelected || isTripped ? 2.5 : 1.5);

                if (container.Child is StackPanel sp && sp.Children.Count >= 2)
                {
                    if (sp.Children[0] is TextBlock nameTb)
                    {
                        nameTb.Text = isTripped ? $"🚨 {tm.Ad}" : $"⚡ {tm.Ad}";
                        nameTb.Foreground = isTripped
                            ? new SolidColorBrush(Color.FromRgb(254, 202, 202))
                            : new SolidColorBrush(Color.FromRgb(192, 132, 252));
                    }
                    if (sp.Children[1] is TextBlock powerTb)
                    {
                        powerTb.Text = isTripped ? "AÇIK" : $"{tm.AnlikGucKw:0} kW";
                        powerTb.Foreground = isTripped
                            ? new SolidColorBrush(Color.FromRgb(252, 165, 165))
                            : Brushes.White;
                    }
                }

                if (container.ToolTip is ToolTip tt && tt.IsOpen)
                {
                    UpdateCalculationToolTipText(tt, BuildSubstationElectricalTooltip(tm));
                }
            }

            // Katener seksiyonlarını güncelle
            foreach (var kvp in _catenarySectionVisuals)
            {
                var sek = kvp.Key;
                var banner = kvp.Value;
                if (banner.Child is StackPanel sp)
                {
                    if (sek.AnlikToplamGucKw > 0)
                    {
                        if (sp.Children.Count < 2)
                        {
                            sp.Children.Add(new TextBlock
                            {
                                Text = $" • {sek.AnlikToplamGucKw:0} kW",
                                FontSize = 10.5,
                                FontWeight = FontWeights.SemiBold,
                                Foreground = new SolidColorBrush(Color.FromRgb(250, 204, 21)),
                                VerticalAlignment = VerticalAlignment.Center,
                                Margin = new Thickness(4, 0, 0, 0)
                            });
                        }
                        else if (sp.Children[1] is TextBlock kwTb)
                        {
                            kwTb.Text = $" • {sek.AnlikToplamGucKw:0} kW";
                        }
                    }
                    else if (sp.Children.Count >= 2)
                    {
                        sp.Children.RemoveAt(1);
                    }
                }

                if (banner.ToolTip is ToolTip tt && tt.IsOpen)
                {
                    UpdateCalculationToolTipText(tt, BuildTrackElectricalTooltip(
                        sek.HatTipi, sek.BaslangicKm, sek.BitisKm,
                        $"Katener seksiyonu: {sek.Ad}", sek.BesleyenTrafolar));
                }
            }

            // Hat çizgileri tooltip'leri açıksa güncelle
            if (_h1Line?.ToolTip is ToolTip tt1 && tt1.IsOpen)
            {
                UpdateCalculationToolTipText(tt1, BuildTrackElectricalTooltip("H1", null, null, "H1 ray / katener"));
            }
            if (_h2Line?.ToolTip is ToolTip tt2 && tt2.IsOpen)
            {
                UpdateCalculationToolTipText(tt2, BuildTrackElectricalTooltip("H2", null, null, "H2 ray / katener"));
            }
        }

        private void DrawTrackLines(double xs, double xe)
        {
            // H1 Rayı (Üst Hat - Darıca -> Depo)
            var h1Line = new Polyline
            {
                Stroke = new SolidColorBrush(Color.FromRgb(56, 189, 248)),
                StrokeThickness = 6,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                ToolTip = CreateCalculationToolTip(BuildTrackElectricalTooltip(
                    "H1",
                    null,
                    null,
                    "H1 ray / katener"))
            };
            AddTrackPathPoints(h1Line, "H1");
            ToolTipService.SetInitialShowDelay(h1Line, 200);
            ToolTipService.SetShowDuration(h1Line, 60000);
            ToolTipService.SetBetweenShowDelay(h1Line, 100);
            h1Line.ToolTipOpening += (s, e) =>
            {
                if (h1Line.ToolTip is ToolTip tt)
                {
                    UpdateCalculationToolTipText(tt, BuildTrackElectricalTooltip("H1", null, null, "H1 ray / katener"));
                }
            };
            _h1Line = h1Line;
            TrackCanvas.Children.Add(h1Line);

            var lblH1 = new TextBlock
            {
                Text = "H1 (Darıca → Depo)",
                FontWeight = FontWeights.Bold,
                FontSize = 12,
                Foreground = new SolidColorBrush(Color.FromRgb(56, 189, 248))
            };
            Canvas.SetLeft(lblH1, xs);
            Canvas.SetTop(lblH1, GetTrackY(0, "H1") - 24);
            TrackCanvas.Children.Add(lblH1);

            // H2 Rayı (Alt Hat - Depo -> Darıca)
            var h2Line = new Polyline
            {
                Stroke = new SolidColorBrush(Color.FromRgb(251, 146, 60)),
                StrokeThickness = 6,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                ToolTip = CreateCalculationToolTip(BuildTrackElectricalTooltip(
                    "H2",
                    null,
                    null,
                    "H2 ray / katener"))
            };
            AddTrackPathPoints(h2Line, "H2");
            ToolTipService.SetInitialShowDelay(h2Line, 200);
            ToolTipService.SetShowDuration(h2Line, 60000);
            ToolTipService.SetBetweenShowDelay(h2Line, 100);
            h2Line.ToolTipOpening += (s, e) =>
            {
                if (h2Line.ToolTip is ToolTip tt)
                {
                    UpdateCalculationToolTipText(tt, BuildTrackElectricalTooltip("H2", null, null, "H2 ray / katener"));
                }
            };
            _h2Line = h2Line;
            TrackCanvas.Children.Add(h2Line);

            var lblH2 = new TextBlock
            {
                Text = "H2 (Depo → Darıca)",
                FontWeight = FontWeights.Bold,
                FontSize = 12,
                Foreground = new SolidColorBrush(Color.FromRgb(251, 146, 60))
            };
            Canvas.SetLeft(lblH2, xs);
            Canvas.SetTop(lblH2, GetTrackY(0, "H2") + 14);
            TrackCanvas.Children.Add(lblH2);
        }

        private void AddTrackPathPoints(Polyline path, string track)
        {
            double lineLength = ViewModel.Data.HatUzunlugu > 0
                ? ViewModel.Data.HatUzunlugu
                : 15394;
            double stepM = Math.Max(10, lineLength / 500);
            for (double position = 0; position < lineLength; position += stepM)
            {
                path.Points.Add(new Point(KmToX(position), GetTrackY(position, track)));
            }
            path.Points.Add(new Point(KmToX(lineLength), GetTrackY(lineLength, track)));
        }

        private void DrawRayParalellemeleri()
        {
            for (int i = 0; i < ViewModel.Data.RayParalellemeleri.Count; i++)
            {
                var rp = ViewModel.Data.RayParalellemeleri[i];
                Point h1Point = new(KmToX(rp.H1BaglantiKm), GetTrackY(rp.H1BaglantiKm, "H1"));
                Point h2Point = new(KmToX(rp.H2BaglantiKm), GetTrackY(rp.H2BaglantiKm, "H2"));

                string rpTooltip = string.Join(Environment.NewLine, new[]
                {
                    $"⊥ Ray Paralelleme Postası: P{rp.No} ({rp.Ad})",
                    "──────────────────────────────────────────────────",
                    $"  • H1 Hattı Bağlantısı: {rp.H1BaglantiKm:0} m (KM {rp.H1BaglantiKm / 1000.0:0.000})",
                    $"  • H2 Hattı Bağlantısı: {rp.H2BaglantiKm:0} m (KM {rp.H2BaglantiKm / 1000.0:0.000})",
                    $"  • İki Hat Arası Mesafe: {Math.Abs(rp.H2BaglantiKm - rp.H1BaglantiKm):0} m",
                    "  • İşlev: Geri dönüş cer akımı direncini düşürür, ray potansiyellerini eşitler ve toprağa kaçak akımı önler."
                });

                var line = new Line
                {
                    X1 = h1Point.X,
                    Y1 = h1Point.Y,
                    X2 = h2Point.X,
                    Y2 = h2Point.Y,
                    Stroke = new SolidColorBrush(Color.FromRgb(120, 144, 156)),
                    StrokeThickness = 2.5,
                    StrokeDashArray = new DoubleCollection { 4, 3 },
                    Tag = rp,
                    ToolTip = CreateCalculationToolTip(rpTooltip)
                };
                AttachItemEvents(line, rp);
                TrackCanvas.Children.Add(line);

                var pin1 = new Ellipse { Width = 8, Height = 8, Fill = new SolidColorBrush(Color.FromRgb(120, 144, 156)), Tag = rp, ToolTip = CreateCalculationToolTip(rpTooltip) };
                Canvas.SetLeft(pin1, h1Point.X - 4); Canvas.SetTop(pin1, h1Point.Y - 4);
                AttachItemEvents(pin1, rp);
                TrackCanvas.Children.Add(pin1);

                var pin2 = new Ellipse { Width = 8, Height = 8, Fill = new SolidColorBrush(Color.FromRgb(120, 144, 156)), Tag = rp, ToolTip = CreateCalculationToolTip(rpTooltip) };
                Canvas.SetLeft(pin2, h2Point.X - 4); Canvas.SetTop(pin2, h2Point.Y - 4);
                AttachItemEvents(pin2, rp);
                TrackCanvas.Children.Add(pin2);
            }
        }

        private void DrawIstasyonlar()
        {
            for (int i = 0; i < ViewModel.Data.Istasyonlar.Count; i++)
            {
                var ist = ViewModel.Data.Istasyonlar[i];
                double x = KmToX(ist.H1OrtaNokta);
                double peronW = MetersToPixels(ist.Uzunluk);
                bool isSelected = ViewModel.SelectedItem == ist;

                string peron1Tooltip = string.Join(Environment.NewLine, new[]
                {
                    $"🚉 {ist.Ad} - H1 Peronu",
                    "──────────────────────────────────────────────────",
                    "  • Hat: H1 Hattı (Darıca → Depo yönü)",
                    $"  • Peron Uzunluğu: {ist.Uzunluk:0} m",
                    $"  • Peron Konumu: {ist.H1OrtaNokta:0.#} m (KM {ist.H1OrtaNokta / 1000.0:0.000})"
                });

                // Karşılıklı Peron 1 (H1 Rayı Üzerinde / Yanında)
                var peron1 = new Border
                {
                    Width = peronW,
                    Height = 6,
                    Background = new SolidColorBrush(isSelected ? Color.FromRgb(52, 211, 153) : Color.FromArgb(200, 16, 185, 129)),
                    BorderBrush = new SolidColorBrush(Color.FromRgb(16, 185, 129)),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(2),
                    Tag = ist,
                    ToolTip = CreateCalculationToolTip(peron1Tooltip)
                };
                AttachItemEvents(peron1, ist);
                Canvas.SetLeft(peron1, x - (peronW / 2));
                Canvas.SetTop(peron1, GetTrackY(ist.H1OrtaNokta, "H1") - 7);
                TrackCanvas.Children.Add(peron1);

                string peron2Tooltip = string.Join(Environment.NewLine, new[]
                {
                    $"🚉 {ist.Ad} - H2 Peronu",
                    "──────────────────────────────────────────────────",
                    "  • Hat: H2 Hattı (Depo → Darıca yönü)",
                    $"  • Peron Uzunluğu: {ist.Uzunluk:0} m",
                    $"  • Peron Konumu: {ist.H2OrtaNokta:0.#} m (KM {ist.H2OrtaNokta / 1000.0:0.000})"
                });

                // Karşılıklı Peron 2 (H2 Rayı Üzerinde / Yanında - Birebir Aynı Metraj ve Genişlik)
                var peron2 = new Border
                {
                    Width = peronW,
                    Height = 6,
                    Background = new SolidColorBrush(isSelected ? Color.FromRgb(52, 211, 153) : Color.FromArgb(200, 16, 185, 129)),
                    BorderBrush = new SolidColorBrush(Color.FromRgb(16, 185, 129)),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(2),
                    Tag = ist,
                    ToolTip = CreateCalculationToolTip(peron2Tooltip)
                };
                AttachItemEvents(peron2, ist);
                Canvas.SetLeft(peron2, x - (peronW / 2));
                Canvas.SetTop(peron2, GetTrackY(ist.H2OrtaNokta, "H2") + 7);
                TrackCanvas.Children.Add(peron2);

                string istTooltip = string.Join(Environment.NewLine, new[]
                {
                    $"🚉 Yolcu İstasyonu: {ist.Ad} ({ist.KisaAd})",
                    "──────────────────────────────────────────────────",
                    $"  • İstasyon Konumu: {ist.H1OrtaNokta:0.#} m (KM {ist.H1OrtaNokta / 1000.0:0.000})",
                    $"  • Peron Uzunluğu: {ist.Uzunluk:0} m (H1 ve H2 hatlarında karşılıklı)",
                    $"  • Yaklaşan Trenler: {(string.IsNullOrWhiteSpace(ist.YaklasanTrenler) ? "Şu anda yaklaşan tren bulunmuyor" : ist.YaklasanTrenler)}",
                    "  • İstasyon Yapısı: Çift hatlı, karşılıklı peronlu yolcu istasyonu"
                });

                // İki Hat Arasındaki Şık ve Kompakt İstasyon Etiket Kapsülü
                var badgeW = 88;
                var badgeH = 34;
                var stationBadge = new Border
                {
                    Width = badgeW,
                    Height = badgeH,
                    Background = new SolidColorBrush(isSelected ? Color.FromArgb(240, 16, 185, 129) : Color.FromArgb(230, 20, 35, 30)),
                    BorderBrush = new SolidColorBrush(isSelected ? Colors.White : Color.FromRgb(52, 211, 153)),
                    BorderThickness = new Thickness(isSelected ? 2 : 1),
                    CornerRadius = new CornerRadius(5),
                    Tag = ist,
                    ToolTip = CreateCalculationToolTip(istTooltip)
                };

                var sp = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
                sp.Children.Add(new TextBlock
                {
                    Text = ist.KisaAd,
                    Foreground = new SolidColorBrush(isSelected ? Colors.White : Color.FromRgb(52, 211, 153)),
                    FontWeight = FontWeights.Bold,
                    FontSize = 11,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxWidth = badgeW - 8
                });
                sp.Children.Add(new TextBlock
                {
                    Text = $"{ist.H1OrtaNokta:0} m",
                    Foreground = new SolidColorBrush(Color.FromRgb(203, 213, 225)),
                    FontSize = 9.5,
                    HorizontalAlignment = HorizontalAlignment.Center
                });
                stationBadge.Child = sp;

                AttachItemEvents(stationBadge, ist);
                Canvas.SetLeft(stationBadge, x - (badgeW / 2));
                Canvas.SetTop(
                    stationBadge,
                    (GetTrackY(ist.H1OrtaNokta, "H1") +
                     GetTrackY(ist.H2OrtaNokta, "H2")) / 2 - (badgeH / 2));
                TrackCanvas.Children.Add(stationBadge);
            }
        }

        private void DrawTrafoMerkezleri()
        {
            for (int i = 0; i < ViewModel.Data.TrafoMerkezleri.Count; i++)
            {
                var tm = ViewModel.Data.TrafoMerkezleri[i];
                double x = KmToX(tm.DilasKonumuH1);
                bool isSelected = ViewModel.SelectedItem == tm;
                bool isTripped = tm.DcKesiciAcik || tm.Durum == "DC KESİCİ AÇILDI";

                Color borderColor = isTripped
                    ? Color.FromRgb(255, 0, 51)
                    : tm.IsOutOfSpec
                        ? Color.FromRgb(239, 68, 68)
                        : tm.NeedsLimitReview
                            ? Color.FromRgb(245, 158, 11)
                            : Color.FromRgb(192, 132, 252);
                Color backgroundColor = isTripped
                    ? Color.FromRgb(127, 29, 29)
                    : tm.IsOutOfSpec
                        ? Color.FromRgb(95, 25, 30)
                        : tm.NeedsLimitReview
                            ? Color.FromRgb(92, 54, 18)
                            : Color.FromRgb(28, 20, 45);

                // Trafoyu ray hattına bağlayan besleme çizgisi
                var feederLine = new Line
                {
                    X1 = x,
                    Y1 = TRAFO_Y + 48,
                    X2 = x,
                    Y2 = GetTrackY(tm.DilasKonumuH1, "H1"),
                    Stroke = isTripped
                        ? new SolidColorBrush(Color.FromArgb(180, 239, 68, 68))
                        : new SolidColorBrush(Color.FromArgb(140, 192, 132, 252)),
                    StrokeThickness = 1.5,
                    StrokeDashArray = isTripped ? new DoubleCollection { 1, 3 } : new DoubleCollection { 2, 2 }
                };
                TrackCanvas.Children.Add(feederLine);

                var container = new Border
                {
                    Width = 84,
                    Height = 48,
                    Background = new SolidColorBrush(isSelected ? Color.FromArgb(240, 88, 28, 135) : Color.FromArgb(230, backgroundColor.R, backgroundColor.G, backgroundColor.B)),
                    BorderBrush = new SolidColorBrush(isSelected ? Colors.White : borderColor),
                    BorderThickness = new Thickness(isSelected || isTripped ? 2.5 : 1.5),
                    CornerRadius = new CornerRadius(6),
                    Tag = tm,
                    ToolTip = CreateCalculationToolTip(BuildSubstationElectricalTooltip(tm))
                };

                var sp = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
                sp.Children.Add(new TextBlock
                {
                    Text = isTripped ? $"🚨 {tm.Ad}" : $"⚡ {tm.Ad}",
                    FontSize = 11,
                    FontWeight = FontWeights.Bold,
                    Foreground = isTripped
                        ? new SolidColorBrush(Color.FromRgb(254, 202, 202))
                        : new SolidColorBrush(Color.FromRgb(192, 132, 252)),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxWidth = 78
                });
                sp.Children.Add(new TextBlock
                {
                    Text = isTripped ? "AÇIK" : $"{tm.AnlikGucKw:0} kW",
                    FontSize = 10.5,
                    FontWeight = FontWeights.Bold,
                    Foreground = isTripped
                        ? new SolidColorBrush(Color.FromRgb(252, 165, 165))
                        : Brushes.White,
                    HorizontalAlignment = HorizontalAlignment.Center
                });
                container.Child = sp;

                AttachItemEvents(container, tm);
                _substationVisuals[tm] = container;
                Canvas.SetLeft(container, x - 42);
                Canvas.SetTop(container, TRAFO_Y);
                TrackCanvas.Children.Add(container);
            }
        }

        private void DrawTrenler()
        {
            for (int i = 0; i < ViewModel.Data.Trenler.Count; i++)
            {
                var tren = ViewModel.Data.Trenler[i];
                double x = KmToX(tren.Konum);
                double y = GetTrackY(tren.Konum, tren.HatTipi);
                bool isH1 = tren.HatTipi == "H1";
                bool isSelected = ViewModel.SelectedItem == tren;

                Color bodyColor = tren.IsOutOfSpec
                    ? Color.FromRgb(220, 38, 38)
                    : tren.NeedsLimitReview
                        ? Color.FromRgb(245, 158, 11)
                        : isH1
                            ? Color.FromRgb(250, 204, 21)
                            : Color.FromRgb(251, 146, 60);

                double trainLengthPx = MetersToPixels(ViewModel.Data.Tren.TrenUzunlugu);
                double trainSymbolWidth = Math.Max(84, trainLengthPx);
                string arrow = tren.Yon == "ileri" ? "➔" : "⬅";
                var trainBox = new Border
                {
                    Width = trainSymbolWidth,
                    Height = 22,
                    Background = new SolidColorBrush(bodyColor),
                    BorderBrush = isSelected
                        ? Brushes.White
                        : tren.IsOutOfSpec
                            ? Brushes.Red
                            : tren.NeedsLimitReview
                                ? Brushes.Orange
                                : Brushes.Black,
                    BorderThickness = new Thickness(isSelected ? 2.5 : 1),
                    CornerRadius = new CornerRadius(5),
                    Tag = tren,
                    ToolTip = CreateCalculationToolTip(BuildTrainElectricalTooltip(tren)),
                    Child = new TextBlock
                    {
                        Text = $"{tren.TrenAdi} {arrow}",
                        FontSize = 10.5,
                        FontWeight = FontWeights.Bold,
                        Foreground = tren.IsOutOfSpec
                            ? Brushes.White
                            : new SolidColorBrush(Color.FromRgb(15, 23, 42)),
                        TextAlignment = TextAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                        TextTrimming = TextTrimming.CharacterEllipsis
                    }
                };
                Panel.SetZIndex(trainBox, 100);

                AttachItemEvents(trainBox, tren);
                _trainVisuals[tren] = trainBox;
                Canvas.SetLeft(trainBox, x - trainSymbolWidth / 2);
                Canvas.SetTop(trainBox, isH1 ? y - 24 : y + 2);
                TrackCanvas.Children.Add(trainBox);
            }
        }

        #endregion

        #region Mouse & Interaction Events

        private void AttachItemEvents(FrameworkElement element, object itemData)
        {
            element.Cursor = Cursors.Hand;
            ToolTipService.SetInitialShowDelay(element, 200);
            ToolTipService.SetShowDuration(element, 60000);
            ToolTipService.SetBetweenShowDelay(element, 100);

            element.ToolTipOpening += (s, e) =>
            {
                RefreshItemToolTip(element, itemData);
            };

            element.MouseLeftButtonDown += (s, e) =>
            {
                if (ViewModel.ActiveToolMode == "DELETE")
                {
                    string itemName = itemData switch
                    {
                        TrenKonumu train => train.TrenAdi,
                        Istasyon station => station.Ad,
                        TrafoMerkezi substation => substation.Ad,
                        RayParalellemesi parallel => parallel.Ad,
                        HizLimiti => "Hız limiti",
                        HatEgimi => "Eğim bölgesi",
                        HatKurbu => "Kurp",
                        KatenerSeksiyonu section => section.Ad,
                        SeksiyonAyirici separator => separator.Ad,
                        _ => "Seçili öğe"
                    };
                    if (MessageBox.Show(
                            $"“{itemName}” silinsin mi?",
                            "Öğeyi sil",
                            MessageBoxButton.YesNo,
                            MessageBoxImage.Warning) == MessageBoxResult.Yes)
                    {
                        DeleteItem(itemData);
                    }
                    e.Handled = true;
                    return;
                }

                ViewModel.SelectedItem = itemData;

                if (ViewModel.ActiveToolMode == "SELECT")
                {
                    _isDragging = true;
                    _draggedItem = itemData;
                    _dragStartMouseX = e.GetPosition(TrackCanvas).X;
                    _dragItemOriginalKm = GetItemKm(itemData);

                    // TrackCanvas üzerinde Capture yap (Element üzerinde değil)
                    TrackCanvas.CaptureMouse();

                    string info = itemData switch
                    {
                        TrenKonumu tr => $"🚃 {tr.TrenAdi} seçildi | Hız: {tr.AnlikHiz:0} km/h, Cer motor gücü: {tr.CekilenGucKw:0} kW, Pantograf neti: {tr.AnlikPantografGucuKw:0} kW, Gerilim: {tr.KatenerGerilimiV:0} V",
                        TrafoMerkezi tm => $"⚡ Trafo {tm.Ad} seçildi | Çekilen Güç: {tm.AnlikGucKw:0} kW (%{tm.YuklenmeYuzdesi:0} Yük)",
                        Istasyon ist => $"🚉 İstasyon {ist.Ad} seçildi | Konum: {ist.H1OrtaNokta:0} m",
                        KatenerSeksiyonu sek => $"⚡ {sek.Ad} seçildi | Aralık: {sek.KonumAraligi}, Güç: {sek.AnlikToplamGucKw:0} kW, Aktif Tren: {sek.AktifTrenSayisi}",
                        // KatenerEtap info removed
                        SeksiyonAyirici ay => $"⫽ {ay.Ad} seçildi | Konum: {ay.Konum:0} m ({ay.Tip})",
                        RayParalellemesi rp => $"⊥ Ray Paralellemesi P{rp.No} seçildi | Konum: {rp.H1BaglantiKm:0} m",
                        HatEgimi eg => $"📐 Eğim Bölgesi seçildi | {eg.AciDerece:0.##}° {eg.Yon} (%{Math.Abs(eg.EgimYuzdesi):0.###}; {eg.Baslangic:0}m - {eg.Bitis:0}m)",
                        HatKurbu kr => $"↩ Kurp Bölgesi seçildi | R={kr.Yaricap:0}m ({kr.Baslangic:0}m - {kr.Bitis:0}m)",
                        _ => $"Seçili: {itemData.GetType().Name}"
                    };
                    ViewModel.StatusText = info;
                    Redraw();
                    e.Handled = true;
                }
            };

            // Öğe üzerinde mouse bırakıldığında sürüklemeyi kesinlikle sonlandır
            element.MouseLeftButtonUp += (s, e) =>
            {
                if (_isDragging)
                {
                    _isDragging = false;
                    _draggedItem = null;
                    if (TrackCanvas.IsMouseCaptured)
                    {
                        TrackCanvas.ReleaseMouseCapture();
                    }
                    Mouse.Capture(null);
                    Redraw();
                    e.Handled = true;
                }
            };

            element.MouseRightButtonUp += (s, e) =>
            {
                ShowContextMenu(itemData, e.GetPosition(this));
                e.Handled = true;
            };

            element.MouseLeftButtonDown += (s, e) =>
            {
                if (e.ClickCount == 2)
                {
                    OpenItemEditDialog(itemData);
                    e.Handled = true;
                }
            };
        }

        private double GetItemKm(object item)
        {
            return item switch
            {
                TrenKonumu t => t.Konum,
                Istasyon ist => ist.H1OrtaNokta,
                TrafoMerkezi tm => tm.DilasKonumuH1,
                RayParalellemesi rp => rp.H1BaglantiKm,
                SeksiyonAyirici ay => ay.Konum,
                KatenerSeksiyonu sek => sek.BaslangicKm,
                // KatenerEtap get km removed
                HizLimiti hz => hz.Baslangic,
                HatEgimi eg => eg.Baslangic,
                HatKurbu kr => kr.Baslangic,
                _ => 0
            };
        }

        private void SetItemKm(object item, double newKm)
        {
            double hat = ViewModel.Data.HatUzunlugu > 0 ? ViewModel.Data.HatUzunlugu : 15394;
            double clamped = Math.Max(0, Math.Min(hat, Math.Round(newKm, 1)));

            switch (item)
            {
                case TrenKonumu t:
                    t.Konum = clamped;
                    break;
                case Istasyon ist:
                    ist.H1OrtaNokta = clamped;
                    ist.H2OrtaNokta = clamped;
                    break;
                case TrafoMerkezi tm:
                    tm.DilasKonumuH1 = clamped;
                    tm.DilasKonumuH2 = clamped;
                    break;
                case RayParalellemesi rp:
                    rp.H1BaglantiKm = clamped;
                    rp.H2BaglantiKm = clamped;
                    break;
                case SeksiyonAyirici ay:
                    ay.Konum = clamped;
                    break;
                case KatenerSeksiyonu sek:
                    double lenSek = sek.BitisKm - sek.BaslangicKm;
                    sek.BaslangicKm = clamped;
                    sek.BitisKm = Math.Min(hat, clamped + lenSek);
                    break;
                // case KatenerEtap removed
                case HizLimiti hz:
                    double lenHz = hz.Bitis - hz.Baslangic;
                    hz.Baslangic = clamped;
                    hz.Bitis = Math.Min(hat, clamped + lenHz);
                    break;
                case HatEgimi eg:
                    double lenEg = eg.Bitis - eg.Baslangic;
                    eg.Baslangic = clamped;
                    eg.Bitis = Math.Min(hat, clamped + lenEg);
                    break;
                case HatKurbu kr:
                    double lenKr = kr.Bitis - kr.Baslangic;
                    kr.Baslangic = clamped;
                    kr.Bitis = Math.Min(hat, clamped + lenKr);
                    break;
            }
        }

        private void TrackCanvas_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (_pendingItem != null)
            {
                return;
            }

            Point p = e.GetPosition(TrackCanvas);
            double km = Math.Round(XToKm(p.X), 1);
            string track = GetNearestTrack(p.X, p.Y);

            if (ViewModel.ActiveToolMode == "STATION")
            {
                int n = ViewModel.Data.Istasyonlar.Count + 1;
                var ist = new Istasyon
                {
                    IstasyonId = n,
                    Ad = $"İstasyon {n}",
                    KisaAd = $"IST{n}",
                    H1OrtaNokta = km,
                    H2OrtaNokta = km,
                    Uzunluk = 120
                };
                StagePendingItem(ist);
            }
            else if (ViewModel.ActiveToolMode == "TRAFO")
            {
                int n = ViewModel.Data.TrafoMerkezleri.Count + 1;
                var tm = new TrafoMerkezi
                {
                    Ad = $"TM-{n}",
                    Istasyon = "",
                    Direnc = 15,
                    DilasKonumuH1 = km,
                    DilasKonumuH2 = km,
                    FiderKabloDirenci = 2,
                    GeriDonusKabloDirenci = 1.5
                };
                StagePendingItem(tm);
            }
            else if (ViewModel.ActiveToolMode == "PARALLEL")
            {
                int n = ViewModel.Data.RayParalellemeleri.Count + 1;
                var rp = new RayParalellemesi
                {
                    No = n,
                    H1BaglantiKm = km,
                    H2BaglantiKm = km
                };
                StagePendingItem(rp);
            }
            else if (ViewModel.ActiveToolMode is "SPEED" or "EGIM" or "KURP")
            {
                _regionStartPoint = p;
                _previewRect = new Rectangle
                {
                    Stroke = Brushes.Cyan,
                    StrokeThickness = 1.5,
                    StrokeDashArray = new DoubleCollection { 4, 3 },
                    Fill = new SolidColorBrush(Color.FromArgb(40, 0, 255, 255))
                };
                TrackCanvas.Children.Add(_previewRect);
                TrackCanvas.CaptureMouse();
            }
        }

        private void TrackCanvas_MouseMove(object sender, MouseEventArgs e)
        {
            Point p = e.GetPosition(TrackCanvas);
            double km = Math.Round(XToKm(p.X), 1);
            string track = GetNearestTrack(p.X, p.Y);

            TxtCursorInfo.Text = $"📍 Konum: {km:0} m ({km / 1000:0.00} km) | Hat: {track}";
            if (_regionStartPoint.HasValue && ViewModel.ActiveToolMode == "KURP")
            {
                string insideTrack = p.Y < _regionStartPoint.Value.Y ? "H1" : "H2";
                TxtCursorInfo.Text += $" | Kurp iç hattı: {insideTrack} | R: {TxtCurveRadius.Text} m";
            }

            // Dragging an existing object
            if (_isDragging && _draggedItem != null)
            {
                double deltaX = p.X - _dragStartMouseX;
                double deltaKm = (deltaX / GetTrackPixelLength()) * ViewModel.Data.HatUzunlugu;
                SetItemKm(_draggedItem, _dragItemOriginalKm + deltaKm);
                Redraw();
            }
            // Region creation preview
            else if (_regionStartPoint.HasValue && _previewRect != null)
            {
                double x1 = Math.Min(_regionStartPoint.Value.X, p.X);
                double x2 = Math.Max(_regionStartPoint.Value.X, p.X);
                string previewTrack = GetNearestTrack(p.X, p.Y);
                double middlePosition = XToKm((_regionStartPoint.Value.X + p.X) / 2);
                double y = GetTrackY(middlePosition, previewTrack) +
                    (previewTrack == "H1" ? -30 : -10);

                Canvas.SetLeft(_previewRect, x1);
                Canvas.SetTop(_previewRect, y);
                _previewRect.Width = Math.Max(1, x2 - x1);
                _previewRect.Height = 40;
            }
        }

        private void TrackCanvas_MouseUp(object sender, MouseButtonEventArgs e)
        {
            if (_isDragging)
            {
                _isDragging = false;
                _draggedItem = null;
                if (TrackCanvas.IsMouseCaptured)
                {
                    TrackCanvas.ReleaseMouseCapture();
                }
                Mouse.Capture(null);
                Redraw();
            }

            if (_regionStartPoint.HasValue)
            {
                Point p = e.GetPosition(TrackCanvas);
                double km1 = Math.Round(XToKm(_regionStartPoint.Value.X), 1);
                double km2 = Math.Round(XToKm(p.X), 1);
                double startKm = Math.Min(km1, km2);
                double endKm = Math.Max(km1, km2);
                string track = GetNearestTrack(p.X, p.Y);

                if (endKm - startKm > 10)
                {
                    if (ViewModel.ActiveToolMode == "SPEED")
                    {
                        StagePendingItem(new HizLimiti
                        {
                            Baslangic = startKm,
                            Bitis = endKm,
                            Limit = 80,
                            HatTipi = track
                        });
                    }
                    else if (ViewModel.ActiveToolMode == "EGIM")
                    {
                        StagePendingItem(new HatEgimi
                        {
                            Baslangic = startKm,
                            Bitis = endKm,
                            HatTipi = track
                        });
                    }
                    else if (ViewModel.ActiveToolMode == "KURP")
                    {
                        double verticalDrag = p.Y - _regionStartPoint.Value.Y;
                        if (Math.Abs(verticalDrag) < 5)
                        {
                            ViewModel.StatusText = "Kurp yönünü belirlemek için mouse'u başlangıç noktasından yukarı veya aşağı sürükleyin.";
                            goto FinishRegion;
                        }

                        if (!double.TryParse(
                                TxtCurveRadius.Text,
                                NumberStyles.Float,
                                CultureInfo.CurrentCulture,
                                out double radius) &&
                            !double.TryParse(
                                TxtCurveRadius.Text,
                                NumberStyles.Float,
                                CultureInfo.InvariantCulture,
                                out radius))
                        {
                            ViewModel.StatusText = "Kurp yarıçapı geçersiz. R (m) alanına pozitif bir değer girin.";
                            goto FinishRegion;
                        }

                        if (radius <= 0)
                        {
                            ViewModel.StatusText = "Kurp yarıçapı sıfırdan büyük olmalıdır.";
                            goto FinishRegion;
                        }

                        string innerTrack = verticalDrag < 0 ? "H1" : "H2";
                        string curveDirection = verticalDrag < 0 ? "Sola" : "Sağa";
                        StagePendingItem(new HatKurbu
                        {
                            Baslangic = startKm,
                            Bitis = endKm,
                            Yaricap = radius,
                            HatTipi = innerTrack,
                            IcHat = innerTrack,
                            Yon = curveDirection
                        });
                    }
                }

            FinishRegion:
                _regionStartPoint = null;
                if (_previewRect != null)
                {
                    TrackCanvas.Children.Remove(_previewRect);
                    _previewRect = null;
                }
                TrackCanvas.ReleaseMouseCapture();
                Redraw();
            }
        }

        private void StagePendingItem(object item)
        {
            _pendingItem = item;
            PendingPreviewPanel.Visibility = Visibility.Visible;
            PendingGradeFields.Visibility = item is HatEgimi ? Visibility.Visible : Visibility.Collapsed;
            if (item is HatEgimi)
            {
                TxtPendingGradeAngle.Text = "1";
                CmbPendingGradeDirection.SelectedIndex = 0;
            }

            UpdatePendingPreviewText();
            Redraw();
        }

        private void UpdatePendingPreviewText()
        {
            if (_pendingItem == null)
            {
                return;
            }

            TxtPendingPreview.Text = _pendingItem switch
            {
                Istasyon station => $"İstasyon {station.Ad} • {station.H1OrtaNokta:0} m",
                TrafoMerkezi substation => $"Trafo merkezi {substation.Ad} • {substation.DilasKonumuH1:0} m",
                RayParalellemesi parallel => $"Ray paralellemesi P{parallel.No} • {parallel.H1BaglantiKm:0} m",
                HizLimiti speed => $"Hız limiti {speed.Limit:0} km/h • {speed.HatTipi} • {speed.Baslangic:0}–{speed.Bitis:0} m",
                HatEgimi grade => BuildGradePreviewText(grade),
                HatKurbu curve => $"Kurp {curve.HatTipi} • {curve.Baslangic:0}–{curve.Bitis:0} m • R={curve.Yaricap:0.##} m",
                _ => "Yeni öğe"
            };
        }

        private string BuildGradePreviewText(HatEgimi grade)
        {
            if (!TryParseNumber(TxtPendingGradeAngle.Text, out double angle) ||
                CmbPendingGradeDirection.SelectedIndex < 0)
            {
                return $"Eğim • {grade.HatTipi} • {grade.Baslangic:0}–{grade.Bitis:0} m • açı/yön girin";
            }

            bool uphill = CmbPendingGradeDirection.SelectedIndex == 0;
            double gradePercent = SimulationFormulas.GradePercentFromAngleDegrees(angle, uphill);
            return $"Eğim • {grade.HatTipi} • {grade.Baslangic:0}–{grade.Bitis:0} m • " +
                   $"{angle:0.##}° • {(uphill ? "yukarı" : "aşağı")} • %{Math.Abs(gradePercent):0.###}";
        }

        private static bool TryParseNumber(string value, out double number) =>
            double.TryParse(value, NumberStyles.Float, CultureInfo.CurrentCulture, out number) ||
            double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out number);

        private void PendingGradeAngle_Changed(object sender, TextChangedEventArgs e)
        {
            if (_pendingItem is HatEgimi)
            {
                UpdatePendingPreviewText();
                Redraw();
            }
        }

        private void PendingGradeDirection_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_pendingItem is HatEgimi)
            {
                UpdatePendingPreviewText();
                Redraw();
            }
        }

        private void ConfirmPendingPreview_Click(object sender, RoutedEventArgs e)
        {
            if (_pendingItem == null)
            {
                return;
            }

            if (_pendingItem is HatEgimi grade)
            {
                if (!TryParseNumber(TxtPendingGradeAngle.Text, out double angle) ||
                    angle < 0 ||
                    angle >= 45 ||
                    CmbPendingGradeDirection.SelectedIndex < 0)
                {
                    MessageBox.Show(
                        "Eğim açısı 0° ile 45° arasında olmalı; yön de seçilmelidir.",
                        "Geçersiz eğim",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                    return;
                }

                grade.SetAngleAndDirection(angle, CmbPendingGradeDirection.SelectedIndex == 0);
            }

            object item = _pendingItem;
            switch (item)
            {
                case Istasyon station:
                    ViewModel.Data.Istasyonlar.Add(station);
                    ViewModel.StatusText = $"İstasyon {station.Ad} eklendi.";
                    break;
                case TrafoMerkezi substation:
                    ViewModel.Data.TrafoMerkezleri.Add(substation);
                    ViewModel.StatusText = $"Trafo merkezi {substation.Ad} eklendi.";
                    break;
                case RayParalellemesi parallel:
                    ViewModel.Data.RayParalellemeleri.Add(parallel);
                    ViewModel.StatusText = $"Ray paralellemesi P{parallel.No} eklendi.";
                    break;
                case HizLimiti speed:
                    ViewModel.Data.HizLimitleri.Add(speed);
                    ViewModel.StatusText = $"Hız limiti ({speed.Limit:0} km/h) eklendi.";
                    break;
                case HatEgimi slope:
                    ViewModel.Data.HatEgimleri.Add(slope);
                    ViewModel.StatusText = $"Eğim ({slope.AciDerece:0.##}°, {slope.Yon}) eklendi.";
                    break;
                case HatKurbu curve:
                    ViewModel.Data.HatKurplari.Add(curve);
                    ViewModel.StatusText =
                        $"Kurp {curve.HatTipi}'ye eklendi; R={curve.Yaricap:0.##} m.";
                    break;
            }

            ViewModel.SelectedItem = item;
            _pendingItem = null;
            PendingPreviewPanel.Visibility = Visibility.Collapsed;
            Redraw();
        }

        private void CancelPendingPreview_Click(object sender, RoutedEventArgs e)
        {
            _pendingItem = null;
            PendingPreviewPanel.Visibility = Visibility.Collapsed;
            ViewModel.StatusText = "Öğe ekleme iptal edildi; hat verisi değiştirilmedi.";
            Redraw();
        }

        private void TrackCanvas_MouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (e.Delta > 0)
            {
                ViewModel.ZoomInCommand.Execute(null);
            }
            else
            {
                ViewModel.ZoomOutCommand.Execute(null);
            }
            e.Handled = true;
        }

        private void OnModeChanged(object sender, RoutedEventArgs e)
        {
            if (sender is RadioButton rb && rb.Tag is string mode)
            {
                ViewModel.SetToolModeCommand.Execute(mode);
            }
        }

        #endregion

        #region Context Menu & Edit Dialog

        private void ShowContextMenu(object item, Point screenPos)
        {
            var menu = new ContextMenu { Background = new SolidColorBrush(Color.FromRgb(28, 29, 45)), Foreground = Brushes.White };

            var miEdit = new MenuItem { Header = "✏️  Özellikleri Düzenle" };
            miEdit.Click += (s, e) => OpenItemEditDialog(item);
            menu.Items.Add(miEdit);

            if (item is TrenKonumu tren)
            {
                var miToggleDir = new MenuItem { Header = "↔️  Yönü Değiştir (İleri / Geri)" };
                miToggleDir.Click += (s, e) =>
                {
                    tren.Yon = tren.Yon == "ileri" ? "geri" : "ileri";
                    Redraw();
                };
                menu.Items.Add(miToggleDir);

                var miToggleTrack = new MenuItem { Header = "↕️  Hattı Değiştir (H1 / H2)" };
                miToggleTrack.Click += (s, e) =>
                {
                    tren.HatTipi = tren.HatTipi == "H1" ? "H2" : "H1";
                    Redraw();
                };
                menu.Items.Add(miToggleTrack);
            }

            menu.Items.Add(new Separator { Background = new SolidColorBrush(Color.FromRgb(50, 52, 75)) });

            var miDelete = new MenuItem { Header = "🗑️  Sil" };
            miDelete.Click += (s, e) => DeleteItem(item);
            menu.Items.Add(miDelete);

            menu.IsOpen = true;
        }

        private void DeleteItem(object item)
        {
            if (Equals(ViewModel.SelectedItem, item))
            {
                ViewModel.SelectedItem = null;
            }

            switch (item)
            {
                case TrenKonumu t: ViewModel.Data.Trenler.Remove(t); break;
                case Istasyon ist: ViewModel.Data.Istasyonlar.Remove(ist); break;
                case TrafoMerkezi tm: ViewModel.Data.TrafoMerkezleri.Remove(tm); break;
                case RayParalellemesi rp: ViewModel.Data.RayParalellemeleri.Remove(rp); break;
                case KatenerSeksiyonu sek: ViewModel.Data.KatenerSeksiyonlari.Remove(sek); break;
                // case KatenerEtap removal removed
                case SeksiyonAyirici ay: ViewModel.Data.SeksiyonAyiricilar.Remove(ay); break;
                case HizLimiti hz: ViewModel.Data.HizLimitleri.Remove(hz); break;
                case HatEgimi eg: ViewModel.Data.HatEgimleri.Remove(eg); break;
                case HatKurbu kr: ViewModel.Data.HatKurplari.Remove(kr); break;
            }
            Redraw();
            ViewModel.StatusText = "Öğe silindi.";
        }

        private void OpenItemEditDialog(object item)
        {
            string dialogHeader = item switch
            {
                TrenKonumu tr => $"🚃 {tr.TrenAdi} Düzenle",
                TrafoMerkezi tm => $"⚡ {tm.Ad} Düzenle",
                Istasyon ist => $"🚉 {ist.Ad} Düzenle",
                KatenerSeksiyonu sek => $"🔌 {sek.Ad} Düzenle",
                SeksiyonAyirici ay => $"⫽ {ay.Ad} Düzenle",
                HizLimiti => "🚦 Hız Limiti Düzenle",
                HatEgimi => "📐 Hat Eğimi Düzenle",
                HatKurbu => "↩ Hat Kurbu Düzenle",
                _ => "✏️ Öğe Düzenle"
            };

            var win = new Window
            {
                Title = dialogHeader,
                Width = 460,
                SizeToContent = SizeToContent.Height,
                MinHeight = 220,
                MaxHeight = 640,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner = this,
                Background = new SolidColorBrush(Color.FromRgb(17, 24, 39)),
                Foreground = Brushes.White,
                FontFamily = new FontFamily("Segoe UI"),
                FontSize = 13.5,
                ResizeMode = ResizeMode.NoResize
            };

            bool isConfirmed = false;
            var root = new StackPanel { Margin = new Thickness(20) };
            root.Children.Add(new TextBlock
            {
                Text = dialogHeader,
                FontSize = 16,
                FontWeight = FontWeights.Bold,
                Foreground = new SolidColorBrush(Color.FromRgb(56, 189, 248)),
                Margin = new Thickness(0, 0, 0, 14)
            });

            void AddField(string label, string initialValue, Action<string> onSave)
            {
                var row = new Grid { Margin = new Thickness(0, 5, 0, 5) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(195) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                row.Children.Add(new TextBlock
                {
                    Text = label,
                    Foreground = new SolidColorBrush(Color.FromRgb(203, 213, 225)),
                    VerticalAlignment = VerticalAlignment.Center,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 0, 12, 0)
                });
                var tb = new TextBox { Text = initialValue };
                Grid.SetColumn(tb, 1);
                row.Children.Add(tb);
                root.Children.Add(row);

                win.Closing += (_, _) =>
                {
                    if (isConfirmed)
                    {
                        onSave(tb.Text);
                    }
                };
            }

            void AddChoice(string label, string initialValue, IReadOnlyList<string> choices, Action<string> onSave)
            {
                var row = new Grid { Margin = new Thickness(0, 5, 0, 5) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(195) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.Children.Add(new TextBlock
                {
                    Text = label,
                    Foreground = new SolidColorBrush(Color.FromRgb(203, 213, 225)),
                    VerticalAlignment = VerticalAlignment.Center,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 0, 12, 0)
                });
                var comboBox = new ComboBox
                {
                    ItemsSource = choices,
                    SelectedItem = initialValue
                };
                Grid.SetColumn(comboBox, 1);
                row.Children.Add(comboBox);
                root.Children.Add(row);
                win.Closing += (_, _) =>
                {
                    if (isConfirmed && comboBox.SelectedItem is string selected)
                    {
                        onSave(selected);
                    }
                };
            }

            switch (item)
            {
                case KatenerSeksiyonu sek:
                    AddField("Seksiyon Adı", sek.Ad, v => sek.Ad = v);
                    AddField("Başlangıç (m)", sek.BaslangicKm.ToString(), v => { if (TryParseNumber(v, out var d)) sek.BaslangicKm = d; });
                    AddField("Bitiş (m)", sek.BitisKm.ToString(), v => { if (TryParseNumber(v, out var d)) sek.BitisKm = d; });
                    AddField("Besleyen Trafolar", sek.BesleyenTrafolar, v => sek.BesleyenTrafolar = v);
                    break;
                case SeksiyonAyirici ay:
                    AddField("Ayırıcı Adı", ay.Ad, v => ay.Ad = v);
                    AddField("Konum (m)", ay.Konum.ToString(), v => { if (TryParseNumber(v, out var d)) ay.Konum = d; });
                    AddField("Tip", ay.Tip, v => ay.Tip = v);
                    break;
                case Istasyon ist:
                    AddField("İstasyon Adı", ist.Ad, v => ist.Ad = v);
                    AddField("Kısa Ad", ist.KisaAd, v => ist.KisaAd = v);
                    AddField("Orta Nokta (m)", ist.H1OrtaNokta.ToString(), v => { if (TryParseNumber(v, out var d)) { ist.H1OrtaNokta = d; ist.H2OrtaNokta = d; } });
                    AddField("Uzunluk (m)", ist.Uzunluk.ToString(), v => { if (TryParseNumber(v, out var d)) ist.Uzunluk = d; });
                    break;
                case TrafoMerkezi tm:
                    AddField("Trafo Adı", tm.Ad, v => tm.Ad = v);
                    AddField("Direnç (mΩ)", tm.Direnc.ToString(), v => { if (TryParseNumber(v, out var d)) tm.Direnc = d; });
                    AddField("Konum H1 (m)", tm.DilasKonumuH1.ToString(), v => { if (TryParseNumber(v, out var d)) { tm.DilasKonumuH1 = d; tm.DilasKonumuH2 = d; } });
                    AddChoice(
                        "Trafo Durumu",
                        tm.DcKesiciAcik ? "Kapalı (Devre Dışı)" : "Açık (Devrede)",
                        new[] { "Açık (Devrede)", "Kapalı (Devre Dışı)" },
                        value =>
                        {
                            bool shouldDisable = value.StartsWith("Kapalı", StringComparison.Ordinal);
                            ViewModel.SetSubstationOutOfService(tm, shouldDisable);
                        });
                    break;
                case TrenKonumu tr:
                    AddField("Tren Adı", tr.TrenAdi, v => tr.TrenAdi = v);
                    AddField("Konum (m)", tr.Konum.ToString(), v => { if (TryParseNumber(v, out var d)) tr.Konum = d; });
                    AddChoice("Hat", tr.HatTipi, new[] { "H1", "H2" }, value => tr.HatTipi = value);
                    AddChoice("Yön", tr.Yon, new[] { "ileri", "geri" }, value => tr.Yon = value);
                    break;
                case HizLimiti hz:
                    AddField("Başlangıç (m)", hz.Baslangic.ToString(), v => { if (TryParseNumber(v, out var d)) hz.Baslangic = d; });
                    AddField("Bitiş (m)", hz.Bitis.ToString(), v => { if (TryParseNumber(v, out var d)) hz.Bitis = d; });
                    AddField("Hız Limiti (km/h)", hz.Limit.ToString(), v => { if (TryParseNumber(v, out var d)) hz.Limit = d; });
                    AddChoice("Hat", hz.HatTipi, new[] { "H1", "H2" }, value => hz.HatTipi = value);
                    break;
                case HatEgimi eg:
                    AddField("Başlangıç (m)", eg.Baslangic.ToString(), v => { if (TryParseNumber(v, out var d)) eg.Baslangic = d; });
                    AddField("Bitiş (m)", eg.Bitis.ToString(), v => { if (TryParseNumber(v, out var d)) eg.Bitis = d; });
                    AddChoice("Hat", eg.HatTipi, new[] { "H1", "H2" }, value => eg.HatTipi = value);
                    AddField("Eğim açısı (°)", eg.AciDerece.ToString(CultureInfo.CurrentCulture), v =>
                    {
                        if (TryParseNumber(v, out double degrees) && degrees >= 0 && degrees < 45)
                        {
                            eg.SetAngleAndDirection(degrees, eg.EgimYuzdesi >= 0);
                        }
                        else
                        {
                            ViewModel.StatusText = "Eğim açısı 0° veya daha büyük ve 45°'den küçük olmalıdır.";
                        }
                    });
                    AddChoice(
                        "Eğim yönü",
                        eg.Yon,
                        new[] { "Yukarı (H1 yönü)", "Aşağı (H1 yönü)" },
                        value => eg.SetAngleAndDirection(eg.AciDerece, value.StartsWith("Yukarı", StringComparison.Ordinal)));
                    break;
                case HatKurbu kr:
                    AddField("Başlangıç (m)", kr.Baslangic.ToString(), v => { if (TryParseNumber(v, out var d)) kr.Baslangic = d; });
                    AddField("Bitiş (m)", kr.Bitis.ToString(), v => { if (TryParseNumber(v, out var d)) kr.Bitis = d; });
                    AddChoice("Hat", kr.HatTipi, new[] { "H1", "H2" }, value =>
                    {
                        kr.HatTipi = value;
                        kr.IcHat = value;
                    });
                    AddField("Yarıçap R (m)", kr.Yaricap.ToString(), v => { if (TryParseNumber(v, out var d)) kr.Yaricap = d; });
                    AddChoice(
                        "H1 yönündeki dönüş",
                        kr.Yon,
                        new[] { "Belirsiz", "Sağa", "Sola" },
                        value => kr.Yon = value);
                    AddChoice(
                        "İç hatta olan katener",
                        kr.IcHat,
                        new[] { "H1", "H2" },
                        value => kr.IcHat = value);
                    break;
            }

            var actions = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 18, 0, 0)
            };
            var btnCancel = new Button
            {
                Content = "İptal",
                IsCancel = true,
                Background = new SolidColorBrush(Color.FromRgb(51, 65, 85)),
                Foreground = Brushes.White,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(16, 8, 16, 8),
                Margin = new Thickness(0, 0, 8, 0)
            };
            var btnOk = new Button
            {
                Content = "✓ Kaydet",
                IsDefault = true,
                Background = new SolidColorBrush(Color.FromRgb(37, 99, 235)),
                Foreground = Brushes.White,
                BorderThickness = new Thickness(0),
                FontWeight = FontWeights.Bold,
                Padding = new Thickness(18, 8, 18, 8)
            };
            btnCancel.Click += (_, _) => win.Close();
            btnOk.Click += (_, _) =>
            {
                isConfirmed = true;
                win.Close();
            };
            actions.Children.Add(btnCancel);
            actions.Children.Add(btnOk);
            root.Children.Add(actions);

            win.Content = root;
            win.ShowDialog();
            if (isConfirmed)
            {
                Redraw();
            }
        }

        private void OnLayoutPresetClick(object sender, RoutedEventArgs e)
        {
            if (sender is not RadioButton rb || rb.Tag is not string preset)
            {
                return;
            }

            switch (preset)
            {
                case "MAP":
                    CanvasRowDef.Height = new GridLength(3, GridUnitType.Star);
                    BottomPanelRowDef.Height = new GridLength(1, GridUnitType.Star);
                    break;
                case "PANEL":
                    CanvasRowDef.Height = new GridLength(1, GridUnitType.Star);
                    BottomPanelRowDef.Height = new GridLength(3, GridUnitType.Star);
                    break;
                case "FULL_PANEL":
                    CanvasRowDef.Height = new GridLength(0, GridUnitType.Pixel);
                    BottomPanelRowDef.Height = new GridLength(1, GridUnitType.Star);
                    break;
                default:
                    CanvasRowDef.Height = new GridLength(9, GridUnitType.Star);
                    BottomPanelRowDef.Height = new GridLength(11, GridUnitType.Star);
                    break;
            }
        }

        private void OnEditSelectedItemClick(object sender, RoutedEventArgs e)
        {
            if (ViewModel.SelectedItem is null)
            {
                ViewModel.StatusText = "Düzenlemek için önce haritadan veya tablodan bir öğe seçin.";
                return;
            }

            OpenItemEditDialog(ViewModel.SelectedItem);
        }

        private void OnRecloseBreakerClick(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement { DataContext: TrafoMerkezi substation })
            {
                ViewModel.RecloseBreaker(substation);
                Redraw();
            }
        }

        private void DataGrid_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (e.Handled || sender is not DependencyObject dep)
            {
                return;
            }

            DependencyObject? parent = VisualTreeHelper.GetParent(dep);
            while (parent is not null and not ScrollViewer)
            {
                parent = VisualTreeHelper.GetParent(parent);
            }

            if (parent is ScrollViewer scrollViewer)
            {
                e.Handled = true;
                var forwarded = new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
                {
                    RoutedEvent = UIElement.MouseWheelEvent,
                    Source = sender
                };
                scrollViewer.RaiseEvent(forwarded);
            }
        }

        private void OnOpenStartupWizard(object sender, RoutedEventArgs e)
        {
            OpenStartupWizard();
        }

        private void OpenStartupWizard()
        {
            var wizard = new Views.StartupWizardWindow(ViewModel.Data)
            {
                Owner = this
            };
            if (wizard.ShowDialog() == true)
            {
                ViewModel.ApplyWizardConfiguration();
                Redraw();
            }
        }

        #endregion
    }
}
