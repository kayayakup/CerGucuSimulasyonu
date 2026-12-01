using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using Microsoft.Win32;
using CerGucuSimulasyonu.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CerGucuSimulasyonu.Services;
using CerGucuSimulasyonu.Reporting;

namespace CerGucuSimulasyonu.ViewModels
{
    public partial class MainViewModel : ObservableObject
    {
        [ObservableProperty]
        private SimulationData _data = new();
        private RailwaySimulationEngine _engine = null!;

        partial void OnDataChanged(SimulationData? oldValue, SimulationData newValue)
        {
            if (oldValue?.Isletme is not null)
            {
                oldValue.Isletme.PropertyChanged -= OnIsletmePropertyChanged;
            }

            if (newValue?.Isletme is not null)
            {
                newValue.Isletme.PropertyChanged += OnIsletmePropertyChanged;
            }
        }

        private void OnIsletmePropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(IsletmeParametreleri.SeferAraligiHeadwaySaniye))
            {
                RescheduleWaitingTrains();
            }
            else if (e.PropertyName == nameof(IsletmeParametreleri.ToplamTrenSayisi))
            {
                SyncTrainCountWithSetting();
            }
        }

        [ObservableProperty]
        private string _activeToolMode = "SELECT";

        [ObservableProperty]
        private double _zoomLevel = 1.0;

        [ObservableProperty]
        private string _statusText = "Hazır | Sol panelden parametreleri belirleyebilir, simülasyonu başlatıp canlı izleyebilirsiniz.";

        [ObservableProperty]
        private object? _selectedItem;

        // Canlı Simülasyon Kontrol Özellikleri
        [ObservableProperty]
        private bool _isSimulationRunning = false;

        [ObservableProperty]
        private bool _isResetting;

        [ObservableProperty]
        private bool _isBusy;

        [ObservableProperty]
        private string _busyTitle = "";

        [ObservableProperty]
        private string _busyDetail = "";

        [ObservableProperty]
        private double _busyProgressPercent;

        [ObservableProperty]
        private bool _isBusyIndeterminate = true;

        [ObservableProperty]
        private bool _canCancelBusy;

        private CancellationTokenSource? _busyCts;

        [ObservableProperty]
        private SimulationRunResult? _lastRunResult;

        [ObservableProperty]
        private IReadOnlyList<ComplianceResult> _complianceResults = Array.Empty<ComplianceResult>();

        [ObservableProperty]
        private int _selectedReportSecond;

        [ObservableProperty]
        private string _reportHoursText = "00";

        [ObservableProperty]
        private string _reportMinutesText = "00";

        [ObservableProperty]
        private string _reportSecondsText = "00";

        [ObservableProperty]
        private string _reportTimeInputStatus = "";

        [ObservableProperty]
        private SimulationSnapshot? _selectedSnapshot;

        [ObservableProperty]
        private IReadOnlyList<SimulationRunResult> _scenarioResults = Array.Empty<SimulationRunResult>();

        [ObservableProperty]
        private double _simulationSpeed = 1.0;
        // Sabit timer aralığı: her 50 ms'de (20 fps) bir Tick atar.
        // dt = BaseSimulationUpdateSeconds * SimulationSpeed şeklinde hesaplanır;
        // böylece SimulationSpeed arttıkça trenler gerçekten daha hızlı hareket eder.
        private const double BaseSimulationUpdateSeconds = 0.05;
        private const double FixedTimerIntervalSeconds = 0.05; // 20 fps, sabit

        partial void OnSimulationSpeedChanged(double value)
        {
            double boundedSpeed = double.IsFinite(value)
                ? Math.Clamp(value, 0.1, 100.0)
                : 1.0;
            if (value != boundedSpeed)
            {
                SimulationSpeed = boundedSpeed;
                return;
            }
            // Timer aralığı artık sabit; SimulationSpeed değişince timer yeniden ayarlamaya gerek yok.
        }

        [ObservableProperty]
        private string _simulationTimeString = "00:00:00";

        // Global Cer Gücü & Enerji Metrikleri (Rapor ve Grafikler İçin)
        [ObservableProperty]
        private double _toplamCekilenGucKw = 0;

        [ObservableProperty]
        private double _toplamRejeneratifGucKw = 0;

        [ObservableProperty]
        private double _netSistemGucuKw = 0;

        [ObservableProperty]
        private double _toplamTuketilenEnerjiKwh = 0;

        [ObservableProperty]
        private double _toplamGeriKazanilanEnerjiKwh = 0;

        [ObservableProperty]
        private double _enYuksekTrafoYukYuzdesi = 0;

        [ObservableProperty]
        private string _enCokYuklenenTrafoAdi = "-";

        [ObservableProperty]
        private double _ortalamaKatenerGerilimiV = 1620;

        [ObservableProperty]
        private double _minHatGerilimiV = 1620;

        [ObservableProperty]
        private double _toplamTasınanYolcu = 0;

        [ObservableProperty]
        private double _ortalamaTrenHiziKmh = 0;

        // Canlı Grafik Referansları (View tarafından bağlanacak)
        public LiveChartsControl? PowerChart { get; set; }
        public LiveChartsControl? VoltageChart { get; set; }
        public LiveChartsControl? SelectedTrainSpeedChart { get; set; }
        public LiveChartsControl? TrafoLoadChart { get; set; }

        private DispatcherTimer? _simTimer;
        private TimeSpan _elapsedSimTime = TimeSpan.Zero;
        private DateTime _lastLiveChartSampleUtc = DateTime.MinValue;
        private bool _isUpdatingReportTime;
        private readonly Random _rand = new();
        private readonly SimulationRecorder _simulationRecorder = new();
        private readonly ScenarioDefinition _activeScenario = new(
            "NORMAL",
            "Normal Isletme",
            "Tum cer gucu trafo merkezleri devrede.",
            90,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        public MainViewModel()
        {
            Data.Isletme.PropertyChanged += OnIsletmePropertyChanged;
            SetupSimulationTimer();
            LoadInitialMockData();
            InitializeEngine();
            BeginRecording();
        }

        public ObservableCollection<BreakerTripEvent> BreakerAlerts { get; } = new();

        [ObservableProperty]
        private bool _hasBreakerAlerts;

        [ObservableProperty]
        private string _latestBreakerAlertSummary = "";

        private void InitializeEngine()
        {
            if (_engine is not null)
            {
                _engine.BreakerTripped -= OnBreakerTripped;
            }
            _engine = new RailwaySimulationEngine(Data);
            _engine.BreakerTripped += OnBreakerTripped;
        }

        private void OnBreakerTripped(BreakerTripEvent evt)
        {
            StatusText = $"🚨 DİKKAT: {evt.SubstationName} DC KESİCİSİ AÇILDI! ({evt.TripReason})";
            _simulationRecorder.RecordBreakerTrips(new[] { evt });
            if (!BreakerAlerts.Any(a => a.SubstationName == evt.SubstationName && a.TimeSecond == evt.TimeSecond))
            {
                BreakerAlerts.Add(evt);
            }
            HasBreakerAlerts = BreakerAlerts.Count > 0;
            LatestBreakerAlertSummary = FormatBreakerAlerts(BreakerAlerts);
        }

        private static string FormatBreakerAlerts(IEnumerable<BreakerTripEvent> alerts)
        {
            return string.Join(
                Environment.NewLine + Environment.NewLine,
                alerts.Select(a => string.IsNullOrWhiteSpace(a.TrainStatesSummary)
                    ? $"• {a.SubstationName} ({a.TimeFormatted}): {a.TripReason}"
                    : $"• {a.SubstationName} ({a.TimeFormatted}): {a.TripReason}{Environment.NewLine}  🚆 Trenler: {a.TrainStatesSummary}"));
        }

        [RelayCommand]
        public void ClearBreakerAlerts()
        {
            BreakerAlerts.Clear();
            HasBreakerAlerts = false;
            LatestBreakerAlertSummary = "";
        }

        public void RecloseBreaker(TrafoMerkezi substation)
        {
            _engine.RecloseBreaker(substation.Ad);
            var stale = BreakerAlerts.Where(a => a.SubstationName == substation.Ad).ToArray();
            foreach (var item in stale)
            {
                BreakerAlerts.Remove(item);
            }
            HasBreakerAlerts = BreakerAlerts.Count > 0;
            LatestBreakerAlertSummary = BreakerAlerts.Count > 0
                ? FormatBreakerAlerts(BreakerAlerts)
                : "";
            StatusText = $"🔌 {substation.Ad} DC kesicisi kapatıldı ve trafo tekrar devreye alındı.";
        }

        public void SetSubstationOutOfService(TrafoMerkezi substation, bool outOfService)
        {
            if (outOfService)
            {
                _engine.OpenBreakerManually(substation.Ad);
                StatusText = $"🔌 {substation.Ad} manuel olarak devre dışı (kapalı) konumuna getirildi.";
            }
            else
            {
                RecloseBreaker(substation);
            }
        }

        public void ResetEngineForUpdatedParameters()
        {
            _elapsedSimTime = TimeSpan.Zero;
            SimulationTimeString = "00:00:00";
            ClearBreakerAlerts();
            InitializeEngine();
            BeginRecording();
            UpdateUiMetricsAndCharts();
        }

        public SimulationRecorder SimulationRecorder => _simulationRecorder;

        public int MaximumReportSecond => LastRunResult?.DurationSeconds ??
                                          SimulationRecorder.MaximumDurationSeconds;
        public string SelectedReportTimeString =>
            FormatSimulationTime(TimeSpan.FromSeconds(SelectedReportSecond));

        partial void OnLastRunResultChanged(SimulationRunResult? value)
        {
            OnPropertyChanged(nameof(MaximumReportSecond));
            ReportTimeInputStatus = "";
            SelectedReportSecond = 0;
            UpdateReportTimeInputs(0);
            SelectedSnapshot = value?.Snapshots.FirstOrDefault();
        }

        partial void OnSelectedReportSecondChanged(int value)
        {
            OnPropertyChanged(nameof(SelectedReportTimeString));
            UpdateReportTimeInputs(value);
            if (LastRunResult is null || LastRunResult.Snapshots.Count == 0)
            {
                SelectedSnapshot = null;
                return;
            }

            SelectedSnapshot = FindNearestSnapshot(LastRunResult.Snapshots, value);
        }

        private static SimulationSnapshot FindNearestSnapshot(
            IReadOnlyList<SimulationSnapshot> snapshots,
            int second)
        {
            int low = 0;
            int high = snapshots.Count - 1;
            while (low <= high)
            {
                int middle = low + (high - low) / 2;
                int snapshotSecond = snapshots[middle].Second;
                if (snapshotSecond == second)
                {
                    return snapshots[middle];
                }

                if (snapshotSecond < second)
                {
                    low = middle + 1;
                }
                else
                {
                    high = middle - 1;
                }
            }

            if (low >= snapshots.Count)
            {
                return snapshots[^1];
            }
            if (high < 0)
            {
                return snapshots[0];
            }

            return second - snapshots[high].Second <= snapshots[low].Second - second
                ? snapshots[high]
                : snapshots[low];
        }

        partial void OnReportHoursTextChanged(string value) => UpdateReportTimeFromInputs();

        partial void OnReportMinutesTextChanged(string value) => UpdateReportTimeFromInputs();

        partial void OnReportSecondsTextChanged(string value) => UpdateReportTimeFromInputs();

        private void UpdateReportTimeFromInputs()
        {
            if (_isUpdatingReportTime)
            {
                return;
            }

            if (!int.TryParse(ReportHoursText, out int hours) ||
                !int.TryParse(ReportMinutesText, out int minutes) ||
                !int.TryParse(ReportSecondsText, out int seconds) ||
                hours < 0 ||
                minutes is < 0 or > 59 ||
                seconds is < 0 or > 59)
            {
                ReportTimeInputStatus = "Saat, dakika ve saniye için geçerli tam sayılar girin.";
                return;
            }

            long requestedSeconds = (long)hours * 3600 + minutes * 60 + seconds;
            int boundedSeconds = (int)Math.Min(requestedSeconds, MaximumReportSecond);
            ReportTimeInputStatus = requestedSeconds > MaximumReportSecond
                ? $"Koşu süresi {FormatSimulationTime(TimeSpan.FromSeconds(MaximumReportSecond))} ile sınırlı."
                : "";
            SelectedReportSecond = boundedSeconds;
        }

        private static string FormatSimulationTime(TimeSpan time) =>
            $"{(int)time.TotalHours:00}:{time.Minutes:00}:{time.Seconds:00}";

        private void UpdateReportTimeInputs(int totalSeconds)
        {
            TimeSpan time = TimeSpan.FromSeconds(Math.Max(0, totalSeconds));
            _isUpdatingReportTime = true;
            try
            {
                ReportHoursText = ((int)time.TotalHours).ToString("00");
                ReportMinutesText = time.Minutes.ToString("00");
                ReportSecondsText = time.Seconds.ToString("00");
            }
            finally
            {
                _isUpdatingReportTime = false;
            }
        }

        private void BeginRecording()
        {
            ClearBreakerAlerts();
            double headway = Data.Isletme.SeferAraligiHeadwaySaniye > 0
                ? Data.Isletme.SeferAraligiHeadwaySaniye
                : 90.0;
            var currentScenario = _activeScenario with { HeadwaySeconds = headway };
            _simulationRecorder.Start(currentScenario);
            _simulationRecorder.CaptureIfDue(Data, _elapsedSimTime.TotalSeconds);
            LastRunResult = null;
            ComplianceResults = Array.Empty<ComplianceResult>();
            SelectedSnapshot = null;
        }

        private void SetupSimulationTimer()
        {
            _simTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(FixedTimerIntervalSeconds)
            };
            _simTimer.Tick += SimTimer_Tick;
        }

        private double CalculateSimulationTimerIntervalSeconds() => FixedTimerIntervalSeconds;

        private void UpdateSimulationTimerInterval()
        {
            // Timer aralığı artık sabit; bu metot geriye dönük uyumluluk için tutuldu.
            if (_simTimer is not null)
            {
                _simTimer.Interval = TimeSpan.FromSeconds(FixedTimerIntervalSeconds);
            }
        }

        public void LoadInitialMockData()
        {
            if (File.Exists("SimulasyonVerileri.json"))
            {
                try
                {
                    LoadData();
                    if (Data.Trenler.Count == 0)
                    {
                        GenerateRandomTrains();
                    }
                    else
                    {
                        StartTrainsAtDepot();
                    }
                    UpdateUiMetricsAndCharts();
                    return;
                }
                catch
                {
                    // Fallback
                }
            }

            // Reported route lengths: H1 ends at 15,394 m and H2 at 15,347 m.
            Data.HatUzunlugu = 15394;

            // 12 İstasyon (DWG Gerçek Metrajları - Karşılıklı Peronlar Eşit)
            var istasyonListesi = new (int id, string ad, string kisa, double pos)[]
            {
                (1, "Darıca Sahil", "SAHİL", 186.1),
                (2, "Darıca Cumhuriyet Meydanı", "CUMHURİYET", 1407.0),
                (3, "Farabi Devlet Hastanesi", "FARABİ", 3327.8),
                (4, "Gebze Marmaray Gar", "GAR", 4421.1),
                (5, "Fatih Devlet Hastanesi", "FATİH", 5790.6),
                (6, "Gebze Kent Meydanı", "MEYDAN", 7131.8),
                (7, "Gebze Stadyum", "STADYUM", 8225.3),
                (8, "Akse Sapağı", "AKSE", 9032.3),
                (9, "Adliye", "ADLİYE", 10366.9),
                (10, "Mutlukent", "MUTLUKENT", 12073.2),
                (11, "OSB", "OSB", 13891.6),
                (12, "Depo / Portal", "DEPO", 15347.0)
            };

            Data.Istasyonlar.Clear();
            foreach (var item in istasyonListesi)
            {
                Data.Istasyonlar.Add(new Istasyon
                {
                    IstasyonId = item.id,
                    Ad = item.ad,
                    KisaAd = item.kisa,
                    H1OrtaNokta = item.pos,
                    H2OrtaNokta = item.pos,
                    Uzunluk = item.id == 11 ? 115 : 100
                });
            }

            // 7 Cer Trafosu
            var trafoListesi = new (string ad, string ist, double pos)[]
            {
                ("TM-1 (Darıca Sahil)", "Darıca Sahil", 186),
                ("TM-2 (Darıca Cumhuriyet)", "Darıca Cumhuriyet", 1407),
                ("TM-3 (Gebze Marmaray Gar)", "Gebze Marmaray Gar", 4421),
                ("TM-4 (Akse Sapağı)", "Akse Sapağı", 9032),
                ("TM-5 (Mutlukent)", "Mutlukent", 12073),
                ("TM-6 (OSB)", "OSB", 13892),
                ("TM-7 (Depo)", "Depo", 15347)
            };

            Data.TrafoMerkezleri.Clear();
            foreach (var tm in trafoListesi)
            {
                Data.TrafoMerkezleri.Add(new TrafoMerkezi
                {
                    Ad = tm.ad,
                    Istasyon = tm.ist,
                    Direnc = 15,
                    DilasKonumuH1 = tm.pos,
                    DilasKonumuH2 = tm.pos,
                    FiderKabloDirenci = 2,
                    GeriDonusKabloDirenci = 1.5
                });
            }

            // Katener Seksiyonları (EK-1 Montaj Karnesi Belgesine Göre Seksiyonlama)
            Data.KatenerSeksiyonlari.Clear();
            Data.KatenerSeksiyonlari.Add(new KatenerSeksiyonu { SeksiyonNo = 1, Ad = "Seksiyon 1 (Darıca Sahil TM-1 Bölgesi)", BaslangicKm = 0, BitisKm = 514, BesleyenTrafolar = "TM-1 (Darıca Sahil)", MontajEtaplari = "Etap 01-07" });
            Data.KatenerSeksiyonlari.Add(new KatenerSeksiyonu { SeksiyonNo = 2, Ad = "Seksiyon 2 (Darıca Cumhuriyet TM-2 Bölgesi)", BaslangicKm = 514, BitisKm = 1433, BesleyenTrafolar = "TM-2 (Darıca Cumhuriyet)", MontajEtaplari = "Etap 09-11" });
            Data.KatenerSeksiyonlari.Add(new KatenerSeksiyonu { SeksiyonNo = 3, Ad = "Seksiyon 3 (Farabi - Marmaray Gar TM-3 Bölgesi)", BaslangicKm = 1433, BitisKm = 4711, BesleyenTrafolar = "TM-3 (Gebze Marmaray Gar)", MontajEtaplari = "Etap 13-35" });
            Data.KatenerSeksiyonlari.Add(new KatenerSeksiyonu { SeksiyonNo = 4, Ad = "Seksiyon 4 (Fatih - Kent Meydanı Bölgesi)", BaslangicKm = 4711, BitisKm = 7032, BesleyenTrafolar = "TM-3 / TM-4", MontajEtaplari = "Etap 37-53" });
            Data.KatenerSeksiyonlari.Add(new KatenerSeksiyonu { SeksiyonNo = 5, Ad = "Seksiyon 5 (Stadyum - Akse Sapağı TM-4 Bölgesi)", BaslangicKm = 7032, BitisKm = 9389, BesleyenTrafolar = "TM-4 (Akse Sapağı)", MontajEtaplari = "Etap 55-65" });
            Data.KatenerSeksiyonlari.Add(new KatenerSeksiyonu { SeksiyonNo = 6, Ad = "Seksiyon 6 (Adliye - Mutlukent TM-5 Bölgesi)", BaslangicKm = 9389, BitisKm = 12186, BesleyenTrafolar = "TM-5 (Mutlukent)", MontajEtaplari = "Etap 67-85" });
            Data.KatenerSeksiyonlari.Add(new KatenerSeksiyonu { SeksiyonNo = 7, Ad = "Seksiyon 7 (OSB - Depo TM-6 & TM-7 Bölgesi)", BaslangicKm = 12186, BitisKm = Data.HatUzunlugu, BesleyenTrafolar = "TM-6 (OSB) / TM-7 (Depo)", MontajEtaplari = "Etap 87+" });

            // Seksiyon Ayırıcılar (İzoleli Overlap - PE 938)
            Data.SeksiyonAyiricilar.Clear();
            double[] isoKms = { 514, 1433, 4711, 7032, 9389, 10300, 12186 };
            for (int i = 0; i < isoKms.Length; i++)
            {
                Data.SeksiyonAyiricilar.Add(new SeksiyonAyirici
                {
                    No = i + 1,
                    Ad = $"İzoleli Overlap ISO-{i + 1}",
                    Konum = isoKms[i],
                    HatTipi = "H1",
                    Tip = "İzoleli Overlap (PE 938)",
                    Aciklama = "Katener Seksiyon Ayırıcı"
                });
            }

            DocumentTrackProfile.Apply(Data);

            // Başlangıç Trenleri
            GenerateRandomTrains();
            UpdateUiMetricsAndCharts();
        }

        #region Canlı Simülasyon Motoru (Simulation Engine)

        [RelayCommand]
        public void ToggleSimulation()
        {
            if (IsResetting)
            {
                return;
            }

            if (IsSimulationRunning)
            {
                StopSimulation();
            }
            else
            {
                StartSimulation();
            }
        }

        [RelayCommand]
        public void StartSimulation()
        {
            if (IsResetting)
            {
                return;
            }

            if (LastRunResult is not null)
            {
                BeginRecording();
            }
            IsSimulationRunning = true;
            _simTimer?.Start();
            StatusText = "▶ Simülasyon BAŞLATILDI — Trenler hat üzerinde hareket ediyor, cer gücü ve enerji canlı hesaplanıyor.";
        }

        [RelayCommand]
        public void StopSimulation()
        {
            IsSimulationRunning = false;
            _simTimer?.Stop();
            if (LastRunResult is null && _simulationRecorder.CurrentRun is not null)
            {
                LastRunResult = _simulationRecorder.Complete();
                ComplianceResults = EvaluateCompliance(LastRunResult);
            }
            StatusText = "⏸ Simülasyon DURDURULDU.";
        }

        [RelayCommand]
        private void CancelBusyOperation()
        {
            _busyCts?.Cancel();
            BusyDetail = "İptal ediliyor, lütfen bekleyin...";
        }

        [RelayCommand]
        public async Task ExportWordReport()
        {
            if (IsBusy)
            {
                return;
            }

            if (LastRunResult is null)
            {
                StatusText = "Önce bir simülasyon koşusu tamamlayın.";
                return;
            }

            var dialog = new SaveFileDialog
            {
                Filter = "Word belgesi (*.docx)|*.docx",
                FileName = $"CerGucu_{LastRunResult.Scenario.Id}_{DateTime.Now:yyyyMMdd_HHmm}.docx"
            };
            if (dialog.ShowDialog() != true)
            {
                return;
            }

            string filePath = dialog.FileName;
            var runResult = LastRunResult;
            var compliance = ComplianceResults;

            _busyCts?.Dispose();
            _busyCts = new CancellationTokenSource();
            var token = _busyCts.Token;

            IsBusy = true;
            CanCancelBusy = true;
            IsBusyIndeterminate = false;
            BusyProgressPercent = 0;
            BusyTitle = "📝 Word Raporu Oluşturuluyor";
            BusyDetail = "Hazırlanıyor...";
            StatusText = "📝 Word raporu oluşturuluyor...";

            var progress = new Progress<(int Step, int TotalSteps, string Message)>(p =>
            {
                BusyProgressPercent = p.TotalSteps > 0 ? (double)p.Step / p.TotalSteps * 100.0 : 0;
                BusyDetail = $"{p.Message} ({p.Step}/{p.TotalSteps})";
            });

            try
            {
                await Task.Run(() => new WordReportExporter().Export(filePath, runResult, compliance, progress, token), token);
                StatusText = $"Word raporu oluşturuldu: {filePath}";
            }
            catch (OperationCanceledException)
            {
                StatusText = "Word raporu oluşturma iptal edildi.";
            }
            catch (Exception ex)
            {
                StatusText = $"Word raporu hatası: {ex.Message}";
            }
            finally
            {
                IsBusy = false;
                CanCancelBusy = false;
                _busyCts?.Dispose();
                _busyCts = null;
            }
        }

        [RelayCommand]
        public async Task ExportExcelReport()
        {
            if (IsBusy)
            {
                return;
            }

            if (LastRunResult is null)
            {
                StatusText = "Önce bir simülasyon koşusu tamamlayın.";
                return;
            }

            var dialog = new SaveFileDialog
            {
                Filter = "Excel çalışma kitabı (*.xlsx)|*.xlsx",
                FileName = $"CerGucu_{LastRunResult.Scenario.Id}_{DateTime.Now:yyyyMMdd_HHmm}.xlsx"
            };
            if (dialog.ShowDialog() != true)
            {
                return;
            }

            string filePath = dialog.FileName;
            var runResult = LastRunResult;
            var compliance = ComplianceResults;

            _busyCts?.Dispose();
            _busyCts = new CancellationTokenSource();
            var token = _busyCts.Token;

            IsBusy = true;
            CanCancelBusy = true;
            IsBusyIndeterminate = false;
            BusyProgressPercent = 0;
            BusyTitle = "📊 Excel Raporu Oluşturuluyor";
            BusyDetail = "Hazırlanıyor...";
            StatusText = "📊 Excel raporu oluşturuluyor...";

            var progress = new Progress<(int Step, int TotalSteps, string Message)>(p =>
            {
                BusyProgressPercent = p.TotalSteps > 0 ? (double)p.Step / p.TotalSteps * 100.0 : 0;
                BusyDetail = $"{p.Message} ({p.Step}/{p.TotalSteps})";
            });

            try
            {
                await Task.Run(() => new ExcelReportExporter().Export(filePath, runResult, compliance, progress, token), token);
                StatusText = $"Excel raporu oluşturuldu: {filePath}";
            }
            catch (OperationCanceledException)
            {
                StatusText = "Excel raporu oluşturma iptal edildi.";
            }
            catch (Exception ex)
            {
                StatusText = $"Excel raporu hatası: {ex.Message}";
            }
            finally
            {
                IsBusy = false;
                CanCancelBusy = false;
                _busyCts?.Dispose();
                _busyCts = null;
            }
        }

        [RelayCommand]
        public async Task RunAllScenarios()
        {
            if (IsBusy)
            {
                return;
            }

            StopSimulation();

            var scenarios = ScenarioCatalog.CreateDefault(Data);
            _busyCts?.Dispose();
            _busyCts = new CancellationTokenSource();
            var token = _busyCts.Token;

            IsBusy = true;
            CanCancelBusy = true;
            IsBusyIndeterminate = false;
            BusyProgressPercent = 0;
            BusyTitle = "🔄 Tüm Senaryolar Koşuluyor (Paralel)";
            BusyDetail = $"0 / {scenarios.Count} senaryo tamamlandı...";
            StatusText = "Toplu senaryo koşusu başlatıldı...";

            var progress = new Progress<ScenarioProgress>(p =>
            {
                BusyProgressPercent = p.TotalCount > 0 ? (double)p.CompletedCount / p.TotalCount * 100.0 : 0;
                BusyDetail = $"{p.CompletedCount} / {p.TotalCount} senaryo tamamlandı • {p.CurrentScenarioName}";
            });

            try
            {
                var runner = new ScenarioRunner();
                ScenarioResults = await runner.RunAsync(Data, scenarios, cancellationToken: token, progress: progress);
                if (ScenarioResults.Count > 0)
                {
                    LastRunResult = ScenarioResults[0];
                    ComplianceResults = EvaluateCompliance(LastRunResult);
                }
                StatusText = $"Toplu senaryo koşusu tamamlandı: {ScenarioResults.Count} senaryo.";
            }
            catch (OperationCanceledException)
            {
                StatusText = "Toplu senaryo koşusu iptal edildi.";
            }
            catch (Exception ex)
            {
                StatusText = $"Senaryo koşusu hatası: {ex.Message}";
            }
            finally
            {
                IsBusy = false;
                CanCancelBusy = false;
                _busyCts?.Dispose();
                _busyCts = null;
            }
        }

        private static IReadOnlyList<ComplianceResult> EvaluateCompliance(SimulationRunResult result)
        {
            var evaluator = new ComplianceEvaluator();
            return evaluator.Evaluate(result, StandardsCatalog.CreateDefault());
        }

        [RelayCommand]
        public async Task ResetSimulation()
        {
            if (IsResetting)
            {
                return;
            }

            bool wasRunning = IsSimulationRunning;
            _simTimer?.Stop();
            IsSimulationRunning = false;
            IsResetting = true;
            StatusText = "🔄 Simülasyon sıfırlanıyor...";
            await Task.Yield();

            try
            {
                _elapsedSimTime = TimeSpan.Zero;
                SimulationTimeString = "00:00:00";

                PowerChart?.Clear();
                VoltageChart?.Clear();
                SelectedTrainSpeedChart?.Clear();
                TrafoLoadChart?.Clear();
                _lastLiveChartSampleUtc = DateTime.MinValue;

                LastRunResult = null;
                ComplianceResults = Array.Empty<ComplianceResult>();
                ScenarioResults = Array.Empty<SimulationRunResult>();
                SelectedSnapshot = null;
                SelectedReportSecond = 0;

                if (Data.Istasyonlar.Count > 0 && Data.TrafoMerkezleri.Count > 0)
                {
                    ResetInfrastructureState();
                    StartTrainsAtDepot();
                }
                else
                {
                    LoadInitialMockData();
                }

                InitializeEngine();
                BeginRecording();
                UpdateUiMetricsAndCharts();
                if (wasRunning)
                {
                    IsResetting = false;
                    StartSimulation();
                    StatusText = "🔄 Simülasyon sıfırlandı ve yeniden başlatıldı.";
                }
                else
                {
                    StatusText = "🔄 Simülasyon sıfırlandı.";
                }
            }
            finally
            {
                IsResetting = false;
            }
        }

        public void ApplyWizardConfiguration()
        {
            _simTimer?.Stop();
            IsSimulationRunning = false;

            _elapsedSimTime = TimeSpan.Zero;
            SimulationTimeString = "00:00:00";

            PowerChart?.Clear();
            VoltageChart?.Clear();
            SelectedTrainSpeedChart?.Clear();
            TrafoLoadChart?.Clear();
            _lastLiveChartSampleUtc = DateTime.MinValue;

            LastRunResult = null;
            ComplianceResults = Array.Empty<ComplianceResult>();
            ScenarioResults = Array.Empty<SimulationRunResult>();
            SelectedSnapshot = null;
            SelectedReportSecond = 0;

            ResetInfrastructureState();
            InitializeEngine();
            BeginRecording();
            OnPropertyChanged(nameof(Data));
            if (Data.Trenler.Count > 0)
            {
                SelectedItem = Data.Trenler[0];
            }
            UpdateUiMetricsAndCharts();

            double headway = Data.Isletme.SeferAraligiHeadwaySaniye > 0
                ? Data.Isletme.SeferAraligiHeadwaySaniye
                : 90.0;
            StatusText = $"⚙️ Parametreler güncellendi. Toplam {Data.Trenler.Count} tren, Sefer aralığı: {headway:0.#} sn.";
        }

        private void ResetInfrastructureState()
        {
            double nominalVoltage = Data.CerKatener.YuksuzDcBaraGerilimi > 0
                ? Data.CerKatener.YuksuzDcBaraGerilimi
                : 1620.0;
            foreach (var sub in Data.TrafoMerkezleri)
            {
                sub.AnlikGucKw = 0;
                sub.AnlikAkimA = 0;
                sub.YuklenmeYuzdesi = 0;
                sub.TrafoYuklenmeYuzdesi = 0;
                sub.AnlikGerilimV = nominalVoltage;
                sub.DcKesiciAcik = false;
                sub.DcKesiciAcmaNedeni = "";
                sub.DcKesiciAcmaZamaniS = 0;
                sub.Durum = "NORMAL";
                sub.BeslenenTrenSayisi = 0;
                sub.IsOutOfSpec = false;
                sub.NeedsLimitReview = false;
                sub.LimitStatus = "Normal";
            }

            foreach (var sec in Data.KatenerSeksiyonlari)
            {
                sec.AnlikToplamGucKw = 0;
                sec.AnlikToplamAkimA = 0;
                sec.OrtalamaGerilimV = nominalVoltage;
                sec.AktifTrenSayisi = 0;
            }
        }

        private void RescheduleWaitingTrains()
        {
            if (Data?.Trenler is null || Data.Trenler.Count == 0)
            {
                return;
            }

            double headway = Data.Isletme.SeferAraligiHeadwaySaniye;
            if (!double.IsFinite(headway) || headway <= 0)
            {
                return;
            }

            var waitingTrains = Data.Trenler
                .Where(t => !t.IsDispatched)
                .OrderBy(t => t.DispatchTimeSeconds)
                .ThenBy(t => t.Id)
                .ToList();

            if (waitingTrains.Count == 0)
            {
                return;
            }

            bool anyDispatched = Data.Trenler.Any(t => t.IsDispatched);
            double simNow = _elapsedSimTime.TotalSeconds;
            double baseTime = anyDispatched
                ? Math.Max(simNow, _engine?.LastDispatchTimeSeconds ?? simNow)
                : simNow;

            for (int i = 0; i < waitingTrains.Count; i++)
            {
                double offset = anyDispatched ? (i + 1) * headway : i * headway;
                waitingTrains[i].DispatchTimeSeconds = baseTime + offset;
                double remaining = Math.Max(0, waitingTrains[i].DispatchTimeSeconds - simNow);
                waitingTrains[i].Durum = $"SEFER BEKLİYOR (~{remaining:0} sn)";
            }

            StatusText = $"⏱️ Sefer aralığı (headway) {headway:0.#} sn olarak güncellendi; bekleyen {waitingTrains.Count} tren yeniden planlandı.";
        }

        private void SyncTrainCountWithSetting()
        {
            if (Data?.Trenler is null || IsSimulationRunning)
            {
                return;
            }

            int targetCount = Math.Clamp(Data.Isletme.ToplamTrenSayisi, 1, 20);
            double headway = Data.Isletme.SeferAraligiHeadwaySaniye > 0
                ? Data.Isletme.SeferAraligiHeadwaySaniye
                : 90.0;

            while (Data.Trenler.Count > targetCount)
            {
                Data.Trenler.RemoveAt(Data.Trenler.Count - 1);
            }

            double startPos = Data.Trenler.Count > 0
                ? Data.Trenler[0].Konum
                : Data.Isletme.IlkTrenBaslangicKonumuMetre;
            string hatTipi = Data.Trenler.Count > 0 ? Data.Trenler[0].HatTipi : "H1";
            string yon = Data.Trenler.Count > 0 ? Data.Trenler[0].Yon : "ileri";

            while (Data.Trenler.Count < targetCount)
            {
                int index = Data.Trenler.Count;
                double dispatchTime = _elapsedSimTime.TotalSeconds + index * headway;
                Data.Trenler.Add(new TrenKonumu
                {
                    Id = index + 1,
                    TrenAdi = $"Tren {index + 1:00}",
                    Konum = startPos,
                    HatTipi = hatTipi,
                    Yon = yon,
                    AnlikHiz = 0,
                    IsDispatched = index == 0 && _elapsedSimTime == TimeSpan.Zero,
                    DispatchTimeSeconds = dispatchTime,
                    Durum = $"SEFER BEKLİYOR (~{Math.Max(0, dispatchTime - _elapsedSimTime.TotalSeconds):0} sn)"
                });
            }

            RescheduleWaitingTrains();
        }

        private void SimTimer_Tick(object? sender, EventArgs e)
        {
            // dt = sabit timer aralığı × SimulationSpeed çarpanı.
            // SimulationSpeed büyüdükçe her Tick'te daha fazla simülasyon süresi geçer → trenler hızlanır.
            double dt = BaseSimulationUpdateSeconds * SimulationSpeed;
            _elapsedSimTime = _elapsedSimTime.Add(TimeSpan.FromSeconds(dt));
            SimulationTimeString = FormatSimulationTime(_elapsedSimTime);

            _engine.AdvanceOneStep(dt);
            _simulationRecorder.RecordBreakerTrips(_engine.BreakerTrips);
            UpdateUiMetricsAndCharts();

            _simulationRecorder.CaptureIfDue(Data, _elapsedSimTime.TotalSeconds);
            if (_simulationRecorder.IsComplete)
            {
                LastRunResult = _simulationRecorder.Complete();
                ComplianceResults = EvaluateCompliance(LastRunResult);
                StopSimulation();
                StatusText = "Simülasyon 1 haftalık kayıt sınırına ulaştı.";
            }
        }

        private void UpdateUiMetricsAndCharts()
        {
            TrenKonumu[] activeTrains = Data.Trenler
                .Where(train => train.IsDispatched && train.IsletimDurumu != "SEFER BEKLİYOR")
                .ToArray();
            double totalTractionKw = activeTrains
                .Where(train => train.CekilenGucKw > 0)
                .Sum(train => train.CekilenGucKw);
            double totalRegenKw = activeTrains
                .Where(t => t.CekilenGucKw < 0)
                .Sum(t => Math.Abs(t.CekilenGucKw));

            ToplamCekilenGucKw = Math.Round(totalTractionKw, 1);
            ToplamRejeneratifGucKw = Math.Round(totalRegenKw, 1);
            NetSistemGucuKw = Math.Round(
                activeTrains.Sum(t => t.AnlikPantografGucuKw),
                1);

            ToplamTuketilenEnerjiKwh = Math.Round(activeTrains.Sum(t => t.ToplamTuketilenEnerjiKwh), 3);
            ToplamGeriKazanilanEnerjiKwh = Math.Round(activeTrains.Sum(t => t.ToplamRejeneratifEnerjiKwh), 3);

            var peakTrafo = Data.TrafoMerkezleri
                .Where(substation =>
                    !substation.DcKesiciAcik &&
                    substation.Durum != "DEVRE DIŞI" &&
                    substation.Durum != "DC KESİCİ AÇILDI")
                .OrderByDescending(t => Math.Max(t.YuklenmeYuzdesi, t.TrafoYuklenmeYuzdesi))
                .FirstOrDefault();
            EnYuksekTrafoYukYuzdesi = peakTrafo == null
                ? 0
                : Math.Max(peakTrafo.YuklenmeYuzdesi, peakTrafo.TrafoYuklenmeYuzdesi);
            EnCokYuklenenTrafoAdi = EnYuksekTrafoYukYuzdesi > 0 ? peakTrafo?.Ad ?? "-" : "-";

            TrenKonumu[] poweredTrains = activeTrains
                .Where(train => train.KatenerGerilimiV > 0)
                .ToArray();
            if (poweredTrains.Length > 0)
            {
                OrtalamaKatenerGerilimiV = Math.Round(poweredTrains.Average(t => t.KatenerGerilimiV), 1);
                MinHatGerilimiV = Math.Round(poweredTrains.Min(t => t.KatenerGerilimiV), 1);
            }
            else
            {
                OrtalamaKatenerGerilimiV = 0;
                MinHatGerilimiV = 0;
            }
            OrtalamaTrenHiziKmh = activeTrains.Length > 0
                ? Math.Round(activeTrains.Average(train => train.AnlikHiz), 1)
                : 0;
            ToplamTasınanYolcu = activeTrains.Sum(train => train.YolcuSayisi);

            foreach (var ist in Data.Istasyonlar)
            {
                var approaching = Data.Trenler
                    .Where(t => (t.Yon == "ileri" && t.Konum <= ist.H1OrtaNokta && (ist.H1OrtaNokta - t.Konum) <= 3000) ||
                                (t.Yon == "geri" && t.Konum >= ist.H1OrtaNokta && (t.Konum - ist.H1OrtaNokta) <= 3000))
                    .OrderBy(t => Math.Abs(t.Konum - ist.H1OrtaNokta))
                    .ToList();

                if (approaching.Any())
                {
                    var trainInfoList = approaching.Select(t =>
                    {
                        double dist = Math.Abs(ist.H1OrtaNokta - t.Konum);
                        int etaSec = t.AnlikHiz > 5 ? (int)(dist / (t.AnlikHiz / 3.6)) : 0;
                        return $"{t.TrenAdi} (~{etaSec} sn | {dist:0}m)";
                    });
                    ist.YaklasanTrenler = string.Join(", ", trainInfoList);
                }
                else
                {
                    ist.YaklasanTrenler = "3 km içinde tren yok";
                }
            }

            DateTime nowUtc = DateTime.UtcNow;
            if (nowUtc - _lastLiveChartSampleUtc >= TimeSpan.FromMilliseconds(200))
            {
                string timeStr = nowUtc.ToLocalTime().ToString("HH:mm:ss");
                PowerChart?.AddPoint(ToplamCekilenGucKw, ToplamRejeneratifGucKw, timeStr);
                VoltageChart?.AddPoint(OrtalamaKatenerGerilimiV, MinHatGerilimiV, timeStr);
                TrafoLoadChart?.AddPoint(EnYuksekTrafoYukYuzdesi, null, timeStr);

                if (SelectedItem is TrenKonumu selTrain)
                {
                    SelectedTrainSpeedChart?.AddPoint(selTrain.AnlikHiz, selTrain.CekilenGucKw, timeStr);
                }

                _lastLiveChartSampleUtc = nowUtc;
            }
        }


        #endregion

        [RelayCommand]
        public void SetToolMode(string mode)
        {
            ActiveToolMode = mode;
            StatusText = mode switch
            {
                "SELECT" => "Mod: Seç & Canlı İzle | Hat üzerindeki öğelere tıklayarak canlı verilerini inceleyin.",
                "DELETE" => "Mod: Sil | Silmek istediğiniz harita öğesine tıklayın ve işlemi onaylayın. Sağ tık menüsü de kullanılabilir.",
                "STATION" => "Mod: İstasyon Ekle | Haritaya tıklayın, önizlemeyi inceleyip onaylayın.",
                "TRAFO" => "Mod: Trafo Merkezi Ekle | Haritaya tıklayın, önizlemeyi inceleyip onaylayın.",
                "SPEED" => "Mod: Hız Limiti Ekle | Sürükleyerek kesimi belirleyin; önizlemeyi onaylayarak ekleyin.",
                "EGIM" => "Mod: Hat Eğimi Ekle | Sürükleyerek kesimi seçin; önizlemede açı ve H1 yönündeki yukarı/aşağı yönü belirleyin.",
                "KURP" => "Mod: Kurp Ekle | Yatayda aralığı seçin; yukarı sürükleme H1'i, aşağı sürükleme H2'yi iç hatta alır. Yarıçapı R alanına yazıp önizlemeyi onaylayın.",
                "PARALLEL" => "Mod: Ray Paralellemesi Ekle | Haritaya tıklayın, önizlemeyi inceleyip onaylayın.",
                _ => $"Mod: {mode}"
            };
        }

        [RelayCommand]
        public void GenerateRandomTrains()
        {
            Data.Trenler.Clear();
            // ToplamTrenSayisi ayarına göre; geçersizse en az 2, en fazla 20 tren
            int trainCount = Math.Clamp(Data.Isletme.ToplamTrenSayisi, 2, 20);
            double depotPosition = GetDepotStartPosition();
            double headwaySeconds = Data.Isletme.SeferAraligiHeadwaySaniye > 0
                ? Data.Isletme.SeferAraligiHeadwaySaniye
                : 90;

            for (int i = 0; i < trainCount; i++)
            {
                Data.Trenler.Add(new TrenKonumu
                {
                    Id = i + 1,
                    TrenAdi = $"Tren {i + 1:00}",
                    Konum = depotPosition,
                    HatTipi = "H2",
                    Yon = "geri",
                    AnlikHiz = 0,
                    IsDispatched = false,
                    DispatchTimeSeconds = i * headwaySeconds,
                    YolcuSayisi = _rand.Next(80, 250),
                    Durum = "DEPO SAHASINDA - SEFER BEKLİYOR"
                });
            }

            if (Data.Trenler.Count > 0)
            {
                SelectedItem = Data.Trenler[0];
            }

            StatusText = $"🎲 {trainCount} tren Depo sahasına yerleştirildi; H2 üzerinden {headwaySeconds:0} sn sefer aralığıyla Darıca yönünde çıkacak.";
        }

        [RelayCommand]
        public void AddSingleTrain()
        {
            int newId = Data.Trenler.Count + 1;
            double headwaySeconds = Data.Isletme.SeferAraligiHeadwaySaniye > 0
                ? Data.Isletme.SeferAraligiHeadwaySaniye
                : 90;
            double dispatchTime = _elapsedSimTime.TotalSeconds +
                Math.Max(1, Data.Trenler.Count) * headwaySeconds;
            var train = new TrenKonumu
            {
                Id = newId,
                TrenAdi = $"Tren {newId:00}",
                Konum = GetDepotStartPosition(),
                HatTipi = "H2",
                Yon = "geri",
                AnlikHiz = 0,
                IsDispatched = false,
                DispatchTimeSeconds = dispatchTime,
                YolcuSayisi = 120,
                Durum = "DEPO SAHASINDA - SEFER BEKLİYOR"
            };
            Data.Trenler.Add(train);
            SelectedItem = train;
            StatusText = $"🚃 Tren #{newId} Depo sahasına eklendi; planlanan çıkış: {dispatchTime:0} sn.";
        }

        private double GetDepotStartPosition()
        {
            double lineLength = Data.HatUzunlugu > 0 ? Data.HatUzunlugu : 15394;
            double depotStationPosition = Data.Istasyonlar
                .Where(station => station.Ad.Contains("depo", StringComparison.OrdinalIgnoreCase))
                .Select(station => station.H2OrtaNokta)
                .DefaultIfEmpty(lineLength)
                .Last();
            return Math.Clamp(depotStationPosition, 0, lineLength);
        }

        private void StartTrainsAtDepot()
        {
            double depotPosition = GetDepotStartPosition();
            double headwaySeconds = Data.Isletme.SeferAraligiHeadwaySaniye > 0
                ? Data.Isletme.SeferAraligiHeadwaySaniye
                : 90;

            for (int i = 0; i < Data.Trenler.Count; i++)
            {
                TrenKonumu train = Data.Trenler[i];
                train.Konum = depotPosition;
                train.HatTipi = "H2";
                train.Yon = "geri";
                train.AnlikHiz = 0;
                train.Ivme = 0;
                train.IsDispatched = false;
                train.DispatchTimeSeconds = _elapsedSimTime.TotalSeconds + i * headwaySeconds;
                train.Durum = "DEPO SAHASINDA - SEFER BEKLİYOR";
                train.IsletimDurumu = "SEFER BEKLİYOR";
                train.LimitStatus = "SEFER BEKLİYOR";
                train.IsOutOfSpec = false;
                train.NeedsLimitReview = false;
                train.IstasyonBeklemeSayaci = 0;
                train.ToplamTuketilenEnerjiKwh = 0;
                train.ToplamRejeneratifEnerjiKwh = 0;
                train.KatEdilenMesafeKm = 0;
                train.CekilenGucKw = 0;
                train.CekilenAkimA = 0;
                train.AnlikPantografGucuKw = 0;
                train.AnlikPantografAkimiA = 0;
            }
        }

        [RelayCommand]
        public void ZoomIn()
        {
            ZoomLevel = Math.Min(5.0, ZoomLevel * 1.25);
            StatusText = $"🔍 Yakınlaştırma: %{(int)(ZoomLevel * 100)}";
        }

        [RelayCommand]
        public void ZoomOut()
        {
            ZoomLevel = Math.Max(0.2, ZoomLevel / 1.25);
            StatusText = $"🔍 Yakınlaştırma: %{(int)(ZoomLevel * 100)}";
        }

        [RelayCommand]
        public void ZoomReset()
        {
            ZoomLevel = 1.0;
            StatusText = "🔍 Yakınlaştırma sıfırlandı (%100)";
        }

        [RelayCommand]
        public void SaveData()
        {
            try
            {
                var options = new JsonSerializerOptions { WriteIndented = true };
                string jsonString = JsonSerializer.Serialize(Data, options);
                File.WriteAllText("SimulasyonVerileri.json", jsonString);
                StatusText = "💾 Simülasyon verileri 'SimulasyonVerileri.json' dosyasına kaydedildi.";
            }
            catch (Exception ex)
            {
                StatusText = $"❌ Kaydetme hatası: {ex.Message}";
            }
        }

        [RelayCommand]
        public void LoadData()
        {
            if (File.Exists("SimulasyonVerileri.json"))
            {
                try
                {
                    string jsonString = File.ReadAllText("SimulasyonVerileri.json");
                    var loadedData = JsonSerializer.Deserialize<SimulationData>(jsonString);
                    if (loadedData != null)
                    {
                        Data = loadedData;
                        foreach (var train in Data.Trenler)
                        {
                            train.CekilenGucKw = 0;
                            train.CekilenAkimA = 0;
                            train.AnlikPantografGucuKw = 0;
                            train.AnlikPantografAkimiA = 0;
                        }
                        StartTrainsAtDepot();
                        InitializeEngine();
                        if (Data.Trenler.Any())
                        {
                            SelectedItem = Data.Trenler.First();
                        }
                        StatusText = "📂 'SimulasyonVerileri.json' dosyasından veriler yüklendi.";
                    }
                }
                catch (Exception ex)
                {
                    StatusText = $"❌ Yükleme hatası: {ex.Message}";
                }
            }
            else
            {
                StatusText = "⚠️ 'SimulasyonVerileri.json' dosyası bulunamadı.";
            }
        }
    }
}
