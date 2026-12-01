using System;
using System.Collections.Generic;
using System.Linq;
using CerGucuSimulasyonu.Models;

namespace CerGucuSimulasyonu.Services
{
    /// <summary>
    /// Central simulation engine that handles train kinematics, power calculations,
    /// transformer loading and catenary voltage updates. All logic previously lived
    /// in MainViewModel (AdvanceSimulationStep & UpdateSimulationCalculations) but
    /// is now consolidated here.
    /// </summary>
    public class RailwaySimulationEngine
    {
        private const double SpeedControlHysteresisKmh = 0.5;
        private const double MinimumBrakingAccelerationMps2 = 0.05;
        private const double MechanicalBrakeTransitionSpeedKmh = 5.0;

        private sealed record SubstationFeed(
            TrafoMerkezi Substation,
            double Weight,
            double SourceResistanceOhm,
            double LineResistanceOhm);

        private sealed record TrainPowerDemand(
            double TractionEffortKn,
            double RegenerativeEffortKn,
            double RequiredBrakingEffortKn,
            double AuxiliaryPowerKw);

        private sealed record TrainMotionStart(
            double PositionM,
            double SpeedKmh,
            string Direction,
            double DistanceKm);

        private sealed record TrainElectricalState(
            TrenKonumu Train,
            IReadOnlyList<SubstationFeed> Feeds,
            TrainPowerDemand Demand);

        private sealed record TrainPowerFlow(
            double TractionEffortKn,
            double RegenerativeEffortKn,
            double TractionPowerKw,
            double RegenerativePowerKw,
            double NetPowerKw,
            double MechanicalBrakeEffortKn);

        private sealed record ElectricalSolution(
            Dictionary<TrenKonumu, TrainPowerFlow> PowerFlows,
            Dictionary<TrenKonumu, double> TrainVoltages,
            Dictionary<TrafoMerkezi, double> SubstationCurrents);

        private readonly SimulationData _data;
        private readonly HashSet<string> _outOfServiceSubstations;
        private readonly Random _rand = new();
        private readonly Dictionary<TrafoMerkezi, double> _over150PercentLoadSeconds = new();
        private readonly Dictionary<TrafoMerkezi, double> _over300PercentLoadSeconds = new();
        private readonly Dictionary<TrafoMerkezi, double> _dcBusVoltagesV = new();
        private readonly Dictionary<TrafoMerkezi, double> _overContinuousCurrentSeconds = new();
        private readonly Dictionary<TrafoMerkezi, double> _overHighCurrentSeconds = new();
        private readonly Dictionary<TrafoMerkezi, double> _reverseCurrentSeconds = new();
        private readonly Dictionary<TrafoMerkezi, double> _undervoltageSeconds = new();
        private readonly Dictionary<TrafoMerkezi, double> _previousCurrents = new();
        private readonly List<BreakerTripEvent> _breakerTrips = new();

        public IReadOnlyList<BreakerTripEvent> BreakerTrips => _breakerTrips;
        public event Action<BreakerTripEvent>? BreakerTripped;

        private double _simTotalElapsed = 0;
        private double _lastDispatchTimeSeconds = 0;
        private const double MaximumElectricalStepSeconds = 0.05;

        public double LastDispatchTimeSeconds => _lastDispatchTimeSeconds;

        public static double SafeRound(double value, int decimals = 1)
        {
            double rounded = Math.Round(value, decimals);
            return Math.Abs(rounded) < 1e-9 ? 0.0 : rounded;
        }

        public void ResetTime()
        {
            _simTotalElapsed = 0;
            _lastDispatchTimeSeconds = 0;
            _over150PercentLoadSeconds.Clear();
            _over300PercentLoadSeconds.Clear();
            _dcBusVoltagesV.Clear();
            _overContinuousCurrentSeconds.Clear();
            _overHighCurrentSeconds.Clear();
            _reverseCurrentSeconds.Clear();
            _undervoltageSeconds.Clear();
            _previousCurrents.Clear();
            _breakerTrips.Clear();
        }

        /// <summary>
        /// Re-closes a tripped DC breaker so the substation can feed the line again.
        /// </summary>
        public void RecloseBreaker(string substationName)
        {
            var substation = _data.TrafoMerkezleri.FirstOrDefault(
                s => string.Equals(s.Ad, substationName, StringComparison.OrdinalIgnoreCase));
            if (substation is null)
            {
                return;
            }

            _outOfServiceSubstations.Remove(substation.Ad);
            _overContinuousCurrentSeconds[substation] = 0;
            _overHighCurrentSeconds[substation] = 0;
            _reverseCurrentSeconds[substation] = 0;
            _undervoltageSeconds[substation] = 0;
            _previousCurrents.Remove(substation);

            substation.DcKesiciAcik = false;
            substation.DcKesiciAcmaNedeni = "";
            substation.DcKesiciAcmaZamaniS = 0;
            substation.Durum = "BOŞTA";
            substation.IsOutOfSpec = false;
            substation.NeedsLimitReview = false;
            substation.LimitStatus = "UYGUN";
        }

        /// <summary>
        /// Manually opens a substation DC breaker and takes the substation out of service.
        /// </summary>
        public void OpenBreakerManually(string substationName)
        {
            var substation = _data.TrafoMerkezleri.FirstOrDefault(
                s => string.Equals(s.Ad, substationName, StringComparison.OrdinalIgnoreCase));
            if (substation is null)
            {
                return;
            }

            _outOfServiceSubstations.Add(substation.Ad);
            substation.DcKesiciAcik = true;
            substation.DcKesiciAcmaNedeni = "Kullanıcı tarafından manuel olarak devre dışı bırakıldı.";
            substation.DcKesiciAcmaZamaniS = SafeRound(_simTotalElapsed, 1);
            substation.Durum = "DEVRE DIŞI";
            substation.IsOutOfSpec = false;
            substation.NeedsLimitReview = false;
            substation.LimitStatus = "MANUEL DEVRE DIŞI";

            substation.AnlikGucKw = 0;
            substation.AnlikAkimA = 0;
            substation.AnlikGerilimV = 0;
            substation.BeslenenTrenSayisi = 0;
            substation.AnlikDogrultucuGucKw = 0;
            substation.AnlikDogrultucuAkimiA = 0;
            substation.AnlikKopruDogrultucuGucuKw = 0;
            substation.AnlikKopruDogrultucuAkimiA = 0;
            substation.AnlikDcDalgalanmaFrekansiHz = 0;
            substation.AnlikRejeneratifDcGucKw = 0;
            substation.AnlikAcGucKw = 0;
            substation.AnlikAcGorunurGucKva = 0;
            substation.AnlikAcAkimiA = 0;
            substation.TrafoYuklenmeYuzdesi = 0;
            substation.AnlikDogrultucuKaybiKw = 0;
            substation.AnlikTrafoKaybiKw = 0;
            substation.YuklenmeYuzdesi = 0;
        }

        public RailwaySimulationEngine(
            SimulationData data,
            IReadOnlySet<string>? outOfServiceSubstations = null)
        {
            _data = data;
            _outOfServiceSubstations = outOfServiceSubstations != null
                ? new HashSet<string>(outOfServiceSubstations, StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            _lastDispatchTimeSeconds = _data.Trenler
                .Where(t => t.IsDispatched)
                .Select(t => t.DispatchTimeSeconds)
                .DefaultIfEmpty(0)
                .Max();
        }

        /// <summary>
        /// Depo terminaline gelen tren için bir sonraki çıkış zamanını headway'e göre hesaplar.
        /// Son gerçekleşen kalkış ve bekleyen trenlerin planlı çıkış zamanlarının üzerine headway ekler;
        /// böylece her tren sefer aralığına uygun sıklıkta hattan çıkar.
        /// </summary>
        private double CalculateNextDepotDeparture(double simNow, SimulationData data)
        {
            double headway = data.Isletme?.SeferAraligiHeadwaySaniye > 0
                ? data.Isletme.SeferAraligiHeadwaySaniye
                : 90.0;

            double latestPlannedDeparture = data.Trenler
                .Where(t => !t.IsDispatched)
                .Select(t => t.DispatchTimeSeconds)
                .DefaultIfEmpty(double.NegativeInfinity)
                .Max();

            double referenceTime = Math.Max(_lastDispatchTimeSeconds, latestPlannedDeparture);
            return Math.Max(simNow, referenceTime + headway);
        }

        /// <summary>
        /// Advance the simulation by the specified time step (seconds).
        /// </summary>
        public void AdvanceOneStep(double dt)
        {
            if (!double.IsFinite(dt) || dt <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(dt));
            }

            double elapsed = 0;
            while (elapsed < dt)
            {
                double step = Math.Min(MaximumElectricalStepSeconds, dt - elapsed);
                AdvanceOneSubstep(step);
                elapsed += step;
            }
        }

        private void AdvanceOneSubstep(double dt)
        {
            _simTotalElapsed += dt;
            double maxLine = _data.HatUzunlugu > 0 ? _data.HatUzunlugu : 15394;
            double minSafeDistance = _data.Isletme?.MinimumTrenMesafesiMetre > 0 ? _data.Isletme.MinimumTrenMesafesiMetre : 400.0;
            double trainWeightTon = _data.Tren.Aw3DoluAgirlik > 0 ? _data.Tren.Aw3DoluAgirlik : 236.0;
            double rotatingMassTon = SimulationFormulas.RotatingMassTon(
                _data.Tren.Aw0BosAgirlik,
                _data.Tren.DonerKutle);
            double effectiveTrainMassTon = SimulationFormulas.EffectiveTrainMassTon(
                trainWeightTon,
                rotatingMassTon);
            double auxiliaryPowerKw = SimulationFormulas.AuxiliaryPowerKw(
                _data.Tren.YardimciGuc > 0 ? _data.Tren.YardimciGuc : 300.0,
                _data.Tren.YardimciGucKullanimOrani);
            var motionStarts = new Dictionary<TrenKonumu, TrainMotionStart>();

            // 1. Kinematic update for each train
            foreach (var tren in _data.Trenler)
            {
                var motionStart = new TrainMotionStart(
                    tren.Konum,
                    tren.AnlikHiz,
                    tren.Yon,
                    tren.KatEdilenMesafeKm);

                // Dispatch check for multi-train headway (e.g. 0s, 90s, 180s)
                if (!tren.IsDispatched)
                {
                    if (_simTotalElapsed >= tren.DispatchTimeSeconds)
                    {
                        tren.IsDispatched = true;
                        _lastDispatchTimeSeconds = _simTotalElapsed;
                        tren.Durum = "SEFERE BAŞLADI";
                        tren.YolcuSayisi = 120;
                    }
                    else
                    {
                        tren.AnlikHiz = 0;
                        tren.Ivme = 0;
                        tren.CekilenGucKw = 0;
                        tren.CekilenAkimA = 0;
                        tren.AnlikPantografGucuKw = 0;
                        tren.AnlikPantografAkimiA = 0;
                        tren.AnlikCekisKuvvetiKn = 0;
                        tren.AnlikRejeneratifFrenKuvvetiKn = 0;
                        tren.AnlikMekanikFrenKuvvetiKn = 0;
                        tren.Durum = $"SEFER BEKLİYOR (~{Math.Max(0, tren.DispatchTimeSeconds - _simTotalElapsed):0} sn)";
                        tren.IsletimDurumu = "SEFER BEKLİYOR";
                        tren.IsOutOfSpec = false;
                        tren.NeedsLimitReview = false;
                        tren.LimitStatus = "SEFER BEKLİYOR";
                        continue;
                    }
                }

                // Station waiting logic
                if (tren.IstasyonBeklemeSayaci > 0)
                {
                    tren.IstasyonBeklemeSayaci -= dt;
                    tren.AnlikHiz = 0;
                    tren.Ivme = 0;
                    tren.Durum = "İSTASYONDA (YOLCU ALIYOR)";
                    tren.IsletimDurumu = "İSTASYONDA";
                    continue;
                }

                // Find next station based on direction
                Istasyon? nextStation = null;
                if (tren.Yon == "ileri")
                {
                    nextStation = _data.Istasyonlar
                        .Where(s => s.H1OrtaNokta > tren.Konum)
                        .OrderBy(s => s.H1OrtaNokta)
                        .FirstOrDefault();
                }
                else
                {
                    nextStation = _data.Istasyonlar
                        .Where(s => s.H1OrtaNokta < tren.Konum)
                        .OrderByDescending(s => s.H1OrtaNokta)
                        .FirstOrDefault();
                }

                double distToNext = 99999;
                if (nextStation != null)
                {
                    distToNext = Math.Abs(nextStation.H1OrtaNokta - tren.Konum);
                    tren.SonrakiIstasyon = nextStation.Ad;
                    tren.SonrakiIstasyonMesafe = Math.Round(distToNext, 0);

                    // If within 25 m and low speed, stop for passengers
                    if (distToNext <= 1 && tren.AnlikHiz <= 1)
                    {
                        tren.Konum = nextStation.H1OrtaNokta;
                        tren.AnlikHiz = 0;
                        tren.Ivme = 0;
                        tren.IstasyonBeklemeSayaci = 6.0;
                        tren.Durum = "İSTASYONDA (YOLCU ALIYOR)";
                        tren.IsletimDurumu = "İSTASYONDA";
                        int degisim = _rand.Next(-20, 30);
                        tren.YolcuSayisi = Math.Max(20, Math.Min(400, tren.YolcuSayisi + degisim));
                        continue;
                    }
                }
                else
                {
                    tren.SonrakiIstasyon = tren.Yon == "ileri" ? "Hat Sonu (Depo)" : "Hat Başı (Sahil)";
                    tren.SonrakiIstasyonMesafe = tren.Yon == "ileri" ? Math.Max(0, maxLine - tren.Konum) : tren.Konum;
                }

                // Determine target speed based on line speed limits and station approach
                double targetSpeed = _data.Tren.MaksIsletmeHizi;
                if (distToNext < 400)
                {
                    targetSpeed = SimulationFormulas.StationApproachSpeedKmh(
                        distToNext,
                        _data.Tren.MaksIsletmeHizi);
                }
                var applicableHizLimiti = _data.HizLimitleri
                    .FirstOrDefault(h => h.HatTipi == tren.HatTipi && tren.Konum >= h.Baslangic && tren.Konum <= h.Bitis);
                if (applicableHizLimiti != null)
                {
                    targetSpeed = Math.Min(targetSpeed, applicableHizLimiti.Limit);
                }

                // Automatic Train Protection (ATP): Safety Distance to leading train on the same track
                TrenKonumu? leadingTrain = null;
                if (tren.Yon == "ileri")
                {
                    leadingTrain = _data.Trenler
                        .Where(t => t != tren && t.IsDispatched && t.HatTipi == tren.HatTipi && t.Yon == tren.Yon && t.Konum > tren.Konum)
                        .OrderBy(t => t.Konum)
                        .FirstOrDefault();
                }
                else
                {
                    leadingTrain = _data.Trenler
                        .Where(t => t != tren && t.IsDispatched && t.HatTipi == tren.HatTipi && t.Yon == tren.Yon && t.Konum < tren.Konum)
                        .OrderByDescending(t => t.Konum)
                        .FirstOrDefault();
                }

                if (leadingTrain != null)
                {
                    double gap = Math.Abs(leadingTrain.Konum - tren.Konum);
                    if (gap < minSafeDistance * 0.7)
                    {
                        targetSpeed = 0; // Emergency safe stop
                    }
                    else if (gap < minSafeDistance)
                    {
                        targetSpeed = Math.Min(
                            targetSpeed,
                            SimulationFormulas.FollowingTrainSpeedLimitKmh(gap, minSafeDistance));
                    }
                }

                tren.HedefHiz = targetSpeed;

                // Acceleration / braking dynamics
                double speedDiff = targetSpeed - tren.AnlikHiz;
                double maximumAcceleration = Math.Max(0, _data.Tren.MaksIvmelenme);
                double maximumDeceleration = Math.Max(0, _data.Tren.MaksFrenlemeIvmesi);
                double jerkLimit = _data.Tren.JerkLimiti > 0 ? _data.Tren.JerkLimiti : 1.0;
                if (speedDiff > SpeedControlHysteresisKmh)
                {
                    double availableEffortKn = _data.Tren.MaximumTractionForceKn(
                        tren.AnlikHiz,
                        tren.KatenerGerilimiV,
                        auxiliaryPowerKw);
                    double resistanceKn = CalculateResistanceKn(tren, trainWeightTon, tren.AnlikHiz);
                    double forceLimitedAcceleration = SimulationFormulas.AccelerationMps2(
                        availableEffortKn,
                        resistanceKn,
                        effectiveTrainMassTon);
                    double requestedAcceleration = Math.Min(
                        maximumAcceleration,
                        Math.Min(forceLimitedAcceleration, speedDiff / 3.6));
                    double appliedAcceleration = SimulationFormulas.JerkLimitedAccelerationMps2(
                        tren.Ivme,
                        requestedAcceleration,
                        jerkLimit,
                        dt);
                    ApplyAcceleration(tren, appliedAcceleration, dt);
                    tren.Durum = "HIZLANIYOR (CER GÜCÜ ÇEKİYOR)";
                }
                else if (speedDiff < -SpeedControlHysteresisKmh)
                {
                    double requestedDeceleration = Math.Min(
                        maximumDeceleration,
                        Math.Max(
                            MinimumBrakingAccelerationMps2,
                            Math.Abs(speedDiff) / 3.6));
                    double appliedAcceleration = SimulationFormulas.JerkLimitedAccelerationMps2(
                        tren.Ivme,
                        -requestedDeceleration,
                        jerkLimit,
                        dt);
                    ApplyAcceleration(tren, appliedAcceleration, dt);
                    tren.Durum = "FRENLİYOR (REJENERATİF FREN)";
                }
                else
                {
                    double appliedAcceleration = SimulationFormulas.JerkLimitedAccelerationMps2(
                        tren.Ivme,
                        0,
                        jerkLimit,
                        dt);
                    ApplyAcceleration(tren, appliedAcceleration, dt);
                    tren.Durum = "SABİT HIZ KONTROLÜ";
                }

                // Position update
                motionStarts[tren] = motionStart;
                double deltaDistance = SimulationFormulas.DistanceMeters(tren.AnlikHiz, dt);
                tren.KatEdilenMesafeKm += SimulationFormulas.MetersToKilometers(deltaDistance);
                if (tren.Yon == "ileri")
                {
                    tren.Konum += deltaDistance;
                    if (tren.Konum >= maxLine)
                    {
                        // Depo terminaline ulaştı (Gebze ucu) → headway ile geri çıkış planla
                        tren.Konum = maxLine;
                        tren.AnlikHiz = 0;
                        tren.Ivme = 0;
                        tren.IsDispatched = false;
                        tren.DispatchTimeSeconds = CalculateNextDepotDeparture(_simTotalElapsed, _data);
                        tren.Yon = "geri";
                        tren.HatTipi = "H2";
                        tren.Durum = $"DEPO (SEFER BEKLİYOR ~{Math.Max(0, tren.DispatchTimeSeconds - _simTotalElapsed):0} sn)";
                    }
                }
                else
                {
                    tren.Konum -= deltaDistance;
                    if (tren.Konum <= 0)
                    {
                        // Sahil terminaline ulaştı (Darıca ucu) → kısa dönüş süresi ile çıkış
                        tren.Konum = 0;
                        tren.AnlikHiz = 0;
                        tren.Ivme = 0;
                        tren.IstasyonBeklemeSayaci = 10.0; // terminal dönüş bekleme (10 sn)
                        tren.Yon = "ileri";
                        tren.HatTipi = "H1";
                    }
                }
            }

            // 2. Solve train power and the shared DC supply voltages together.
            double nominalVoltage = _data.CerKatener.YuksuzDcBaraGerilimi > 0
                ? _data.CerKatener.YuksuzDcBaraGerilimi
                : 1620.0;
            double maximumOperatingVoltage = _data.Tren.MaksGerilim > 0
                ? _data.Tren.MaksGerilim
                : 1800.0;
            double minimumOperatingVoltage = _data.Tren.MinIsletmeGerilimi > 0
                ? _data.Tren.MinIsletmeGerilimi
                : (_data.Tren.MinGerilim > 0 ? _data.Tren.MinGerilim : 1000.0);
            double maximumElectricalVoltage = _data.Tren.RegenerativeVoltageCutoffV(maximumOperatingVoltage);
            double efficiency = _data.Tren.TrenVerimi > 0
                ? SimulationFormulas.PercentToRatio(_data.Tren.TrenVerimi)
                : 0.85;
            var electricalStates = _data.Trenler
                .Where(train => train.IsDispatched)
                .Select(train => new TrainElectricalState(
                    train,
                    GetSubstationFeeds(train),
                    CreatePowerDemand(train, trainWeightTon, effectiveTrainMassTon, auxiliaryPowerKw)))
                .ToArray();
            foreach (var substation in _data.TrafoMerkezleri)
            {
                if (!_outOfServiceSubstations.Contains(substation.Ad) &&
                    !_dcBusVoltagesV.ContainsKey(substation))
                {
                    _dcBusVoltagesV[substation] = nominalVoltage;
                }
            }

            var busVoltages = _data.TrafoMerkezleri
                .Where(substation => !_outOfServiceSubstations.Contains(substation.Ad))
                .ToDictionary(
                    substation => substation,
                    substation => _dcBusVoltagesV[substation]);
            ElectricalSolution solution = SolveElectricalNetwork(
                electricalStates,
                busVoltages,
                maximumElectricalVoltage,
                efficiency);

            double elapsedElectricalTime = 0;
            while (elapsedElectricalTime < dt)
            {
                double electricalStep = Math.Min(
                    MaximumElectricalStepSeconds,
                    dt - elapsedElectricalTime);
                foreach (var substation in _data.TrafoMerkezleri)
                {
                    if (_outOfServiceSubstations.Contains(substation.Ad))
                    {
                        continue;
                    }

                    double ratedRectifierPowerKw = _data.CerKatener.DogrultucuGucu > 0
                        ? _data.CerKatener.DogrultucuGucu
                        : 3000.0;
                    double maximumRectifierCurrentA = ratedRectifierPowerKw * 1000.0 /
                                                      Math.Max(1, nominalVoltage);
                    double transformerResistanceMilliOhm = substation.Direnc > 0
                        ? substation.Direnc
                        : _data.CerKatener.TrafoIcDirenci;
                    double sourceResistanceOhm = Math.Max(
                        0.000001,
                        SimulationFormulas.SourceResistanceOhm(
                            transformerResistanceMilliOhm,
                            substation.FiderKabloDirenci,
                            substation.GeriDonusKabloDirenci));
                    double busVoltage = SimulationFormulas.AdvanceDiodeRectifierBusVoltage(
                        busVoltages[substation],
                        solution.SubstationCurrents.GetValueOrDefault(substation),
                        electricalStep,
                        _data.CerKatener.DcBaraEsdegerKapasitansiFarad,
                        nominalVoltage,
                        sourceResistanceOhm,
                        maximumRectifierCurrentA,
                        maximumElectricalVoltage);
                    busVoltages[substation] = busVoltage;
                    _dcBusVoltagesV[substation] = busVoltage;
                }

                foreach (var state in electricalStates)
                {
                    TrainPowerFlow flow = solution.PowerFlows[state.Train];
                    state.Train.ToplamTuketilenEnerjiKwh += SimulationFormulas.EnergyKwh(
                        Math.Max(0, flow.NetPowerKw),
                        electricalStep);
                    state.Train.ToplamRejeneratifEnerjiKwh += SimulationFormulas.EnergyKwh(
                        flow.RegenerativePowerKw,
                        electricalStep);
                }

                elapsedElectricalTime += electricalStep;
                solution = SolveElectricalNetwork(
                    electricalStates,
                    busVoltages,
                    maximumElectricalVoltage,
                    efficiency);
            }

            foreach (var state in electricalStates)
            {
                var train = state.Train;
                var flow = solution.PowerFlows[train];
                double voltage = solution.TrainVoltages[train];
                double pantographCurrent = SimulationFormulas.CurrentA(flow.NetPowerKw, voltage);
                double signedTractionPower = SimulationFormulas.SignedTractionPowerKw(
                    flow.TractionPowerKw,
                    flow.RegenerativePowerKw);
                double signedTractionCurrent = SimulationFormulas.CurrentA(signedTractionPower, voltage);
                double realRegenCurrentA = voltage > 0 ? (flow.RegenerativePowerKw * 1000.0 / voltage) : 0.0;

                train.KatenerGerilimiV = SafeRound(voltage, 1);
                train.AnlikCekisKuvvetiKn = SafeRound(flow.TractionEffortKn, 1);
                train.AnlikRejeneratifFrenKuvvetiKn = SafeRound(flow.RegenerativeEffortKn, 1);
                train.AnlikMekanikFrenKuvvetiKn = SafeRound(flow.MechanicalBrakeEffortKn, 1);
                train.CekilenGucKw = SafeRound(signedTractionPower, 1);
                train.CekilenAkimA = SafeRound(signedTractionCurrent, 1);
                train.AnlikPantografGucuKw = SafeRound(flow.NetPowerKw, 1);
                train.AnlikPantografAkimiA = SafeRound(pantographCurrent, 1);
                train.AnlikRejeneratifAkimiA = SafeRound(realRegenCurrentA, 1);
                train.EnYakinTrafo = state.Feeds
                    .OrderByDescending(feed => feed.Weight)
                    .FirstOrDefault()
                    ?.Substation.Ad ?? "Besleme yok";
                UpdateMotionFromElectricalForces(
                    train,
                    flow,
                    state.Demand,
                    motionStarts,
                    trainWeightTon,
                    effectiveTrainMassTon,
                    maxLine,
                    dt);
                train.IsletimDurumu = DetermineOperatingMode(state, flow);
                if (train.Durum.StartsWith("CER KUVVETİ/AKIMI SINIRLI", StringComparison.Ordinal))
                {
                    train.IsletimDurumu = "CER KUVVETİ/AKIMI SINIRLI";
                }
                UpdateTrainLimitStatus(train, minimumOperatingVoltage, maximumOperatingVoltage);
            }

            UpdateCatenarySectionMetrics();

            // 3. Publish transformer output using the solved current and voltage, and verify DC Breaker protection limits.
            foreach (var substation in _data.TrafoMerkezleri)
            {
                if (_outOfServiceSubstations.Contains(substation.Ad))
                {
                    substation.AnlikGucKw = 0;
                    substation.BeslenenTrenSayisi = 0;
                    substation.AnlikAkimA = 0;
                    substation.YuklenmeYuzdesi = 0;
                    substation.AnlikGerilimV = 0;
                    substation.AnlikDogrultucuGucKw = 0;
                    substation.AnlikDogrultucuAkimiA = 0;
                    substation.AnlikKopruDogrultucuGucuKw = 0;
                    substation.AnlikKopruDogrultucuAkimiA = 0;
                    substation.AnlikDcDalgalanmaFrekansiHz = 0;
                    substation.AnlikRejeneratifDcGucKw = 0;
                    substation.AnlikAcGucKw = 0;
                    substation.AnlikAcGorunurGucKva = 0;
                    substation.AnlikAcAkimiA = 0;
                    substation.TrafoYuklenmeYuzdesi = 0;
                    substation.AnlikDogrultucuKaybiKw = 0;
                    substation.AnlikTrafoKaybiKw = 0;
                    if (!substation.DcKesiciAcik)
                    {
                        substation.Durum = "DEVRE DIŞI";
                        substation.IsOutOfSpec = false;
                        substation.NeedsLimitReview = false;
                        substation.LimitStatus = "DEVRE DIŞI";
                    }
                    else
                    {
                        substation.Durum = "DC KESİCİ AÇILDI";
                        substation.IsOutOfSpec = true;
                        substation.NeedsLimitReview = true;
                        substation.LimitStatus = "DC KESİCİ AÇIK";
                    }
                    _over150PercentLoadSeconds[substation] = 0;
                    _over300PercentLoadSeconds[substation] = 0;
                    continue;
                }

                double current = solution.SubstationCurrents.GetValueOrDefault(substation);
                double voltage = busVoltages.GetValueOrDefault(substation, nominalVoltage);
                double powerKw = SimulationFormulas.DcPowerKw(current, voltage);
                double transformerResistanceMilliOhm = substation.Direnc > 0
                    ? substation.Direnc
                    : _data.CerKatener.TrafoIcDirenci;
                double sourceResistanceOhm = Math.Max(
                    0.000001,
                    SimulationFormulas.SourceResistanceOhm(
                        transformerResistanceMilliOhm,
                        substation.FiderKabloDirenci,
                        substation.GeriDonusKabloDirenci));
                double ratedRectifierPowerKw = _data.CerKatener.DogrultucuGucu > 0
                    ? _data.CerKatener.DogrultucuGucu
                    : 3000.0;
                double maximumRectifierCurrentA = ratedRectifierPowerKw * 1000.0 /
                                                  Math.Max(1, nominalVoltage);
                double rectifierOutputCurrentA = SimulationFormulas.DiodeRectifierOutputCurrentA(
                    nominalVoltage,
                    voltage,
                    sourceResistanceOhm,
                    maximumRectifierCurrentA);
                double rectifierOutputPowerKw = SimulationFormulas.DcPowerKw(
                    rectifierOutputCurrentA,
                    voltage);
                (double bridgePowerKw, double bridgeCurrentA) =
                    SimulationFormulas.ParallelBridgeOutput(
                        rectifierOutputPowerKw,
                        rectifierOutputCurrentA,
                        bridgeCount: 2);
                double regenerativeDcPowerKw = Math.Max(0, -powerKw);
                int fedCount = electricalStates.Count(state =>
                    Math.Abs(solution.PowerFlows[state.Train].NetPowerKw) > 1 &&
                    state.Feeds.Any(feed =>
                        feed.Substation == substation && feed.Weight > 0.15));
                double ratedTransformerPowerKva = _data.CerKatener.TrafoGucu > 0
                    ? _data.CerKatener.TrafoGucu
                    : 3300.0;
                double rectifierEfficiency = SimulationFormulas.PercentToRatio(
                    _data.CerKatener.DogrultucuVerimiYuzde);
                double transformerEfficiency = SimulationFormulas.PercentToRatio(
                    _data.CerKatener.TrafoVerimiYuzde);
                double rectifierInputPowerKw = SimulationFormulas.ConverterInputPowerKw(
                    rectifierOutputPowerKw,
                    rectifierEfficiency);
                double acInputPowerKw = SimulationFormulas.ConverterInputPowerKw(
                    rectifierInputPowerKw,
                    transformerEfficiency);
                double acApparentPowerKva = SimulationFormulas.ThreePhaseApparentPowerKva(
                    acInputPowerKw,
                    _data.CerKatener.DogrultucuGucFaktoru);
                double acLineVoltageV = _data.CerKatener.TrafoPrimerGerilimiKv * 1000.0;
                double acInputCurrentA = SimulationFormulas.ThreePhaseLineCurrentA(
                    acApparentPowerKva,
                    acLineVoltageV);
                double rectifierLoadPercent = SimulationFormulas.LoadPercent(
                    rectifierOutputPowerKw,
                    ratedRectifierPowerKw);
                double transformerLoadPercent = SimulationFormulas.RatedLoadPercent(
                    acApparentPowerKva,
                    ratedTransformerPowerKva);
                double maximumEquipmentLoadPercent = Math.Max(rectifierLoadPercent, transformerLoadPercent);

                substation.AnlikGucKw = SafeRound(powerKw, 1);
                substation.BeslenenTrenSayisi = fedCount;
                substation.AnlikAkimA = SafeRound(current, 1);
                substation.AnlikGerilimV = SafeRound(voltage, 1);
                substation.AnlikDogrultucuGucKw = SafeRound(rectifierOutputPowerKw, 1);
                substation.AnlikDogrultucuAkimiA = SafeRound(rectifierOutputCurrentA, 1);
                substation.AnlikKopruDogrultucuGucuKw = SafeRound(bridgePowerKw, 1);
                substation.AnlikKopruDogrultucuAkimiA = SafeRound(bridgeCurrentA, 1);
                substation.AnlikDcDalgalanmaFrekansiHz =
                    SimulationFormulas.TwelvePulseRippleFrequencyHz(
                        _data.CerKatener.AcFrekansiHz);
                substation.AnlikRejeneratifDcGucKw = SafeRound(regenerativeDcPowerKw, 1);
                substation.AnlikAcGucKw = SafeRound(acInputPowerKw, 1);
                substation.AnlikAcGorunurGucKva = SafeRound(acApparentPowerKva, 1);
                substation.AnlikAcAkimiA = SafeRound(acInputCurrentA, 1);
                substation.TrafoYuklenmeYuzdesi = SafeRound(transformerLoadPercent, 1);
                substation.AnlikDogrultucuKaybiKw = SafeRound(
                    Math.Max(0, rectifierInputPowerKw - rectifierOutputPowerKw),
                    1);
                substation.AnlikTrafoKaybiKw = SafeRound(
                    Math.Max(0, acInputPowerKw - rectifierInputPowerKw),
                    1);
                substation.YuklenmeYuzdesi = SafeRound(rectifierLoadPercent, 1);
                UpdateSubstationLimitStatus(
                    substation,
                    voltage,
                    maximumEquipmentLoadPercent,
                    dt,
                    minimumOperatingVoltage,
                    maximumOperatingVoltage);
                substation.Durum = powerKw switch
                {
                    < -5 => "REJENERATİF",
                    _ when maximumEquipmentLoadPercent > 300 => "AŞIRI YÜK",
                    _ when maximumEquipmentLoadPercent > 150 => "YÜKSEK YÜK (DUTY SINIRI)",
                    _ when maximumEquipmentLoadPercent > 100 => "ANMA GÜCÜ ÜSTÜ",
                    _ when maximumEquipmentLoadPercent > 5 => "NORMAL",
                    _ => "BOŞTA"
                };

                // --- DC KESİCİ KORUMA KONTROLÜ (DC Feeder Breaker Protection) ---
                var cerKatener = _data.CerKatener;
                double continuousCurrentLimit = double.IsFinite(cerKatener.DcKesiciSurekliAkimiA) && cerKatener.DcKesiciSurekliAkimiA > 0
                    ? cerKatener.DcKesiciSurekliAkimiA
                    : 2000.0;
                double continuousDelay = double.IsFinite(cerKatener.DcKesiciSurekliAkımGecikmesiS) && cerKatener.DcKesiciSurekliAkımGecikmesiS >= 0
                    ? cerKatener.DcKesiciSurekliAkımGecikmesiS
                    : 10.0;
                double highCurrentLimit = double.IsFinite(cerKatener.DcKesiciYuksekAkimiA) && cerKatener.DcKesiciYuksekAkimiA > 0
                    ? cerKatener.DcKesiciYuksekAkimiA
                    : 3000.0;
                double highDelay = double.IsFinite(cerKatener.DcKesiciYuksekAkimGecikmesiS) && cerKatener.DcKesiciYuksekAkimGecikmesiS >= 0
                    ? cerKatener.DcKesiciYuksekAkimGecikmesiS
                    : 1.0;
                double instantCurrentLimit = double.IsFinite(cerKatener.DcKesiciAniAcmaAkimiA) && cerKatener.DcKesiciAniAcmaAkimiA > 0
                    ? cerKatener.DcKesiciAniAcmaAkimiA
                    : 6000.0;
                double reverseCurrentLimit = double.IsFinite(cerKatener.DcKesiciTersAkimiA) && cerKatener.DcKesiciTersAkimiA > 0
                    ? cerKatener.DcKesiciTersAkimiA
                    : 800.0;
                double reverseDelay = double.IsFinite(cerKatener.DcKesiciTersAkimGecikmesiS) && cerKatener.DcKesiciTersAkimGecikmesiS >= 0
                    ? cerKatener.DcKesiciTersAkimGecikmesiS
                    : 0.5;
                double undervoltageLimit = double.IsFinite(cerKatener.DcKesiciDusukGerilimV) && cerKatener.DcKesiciDusukGerilimV > 0
                    ? cerKatener.DcKesiciDusukGerilimV
                    : 750.0;
                double undervoltageDelay = double.IsFinite(cerKatener.DcKesiciDusukGerilimGecikmesiS) && cerKatener.DcKesiciDusukGerilimGecikmesiS >= 0
                    ? cerKatener.DcKesiciDusukGerilimGecikmesiS
                    : 2.0;
                double diDtLimit = double.IsFinite(cerKatener.DcKesiciDiDtSiniriAps) && cerKatener.DcKesiciDiDtSiniriAps > 0
                    ? cerKatener.DcKesiciDiDtSiniriAps
                    : 15000.0;

                // Hem net fider akımını hem de doğrultucu çıkış akımını izleyerek tutarsızlıkları önle
                double forwardCurrent = Math.Max(current, rectifierOutputCurrentA);
                double tripMeasuredCurrent = forwardCurrent;

                bool breakerTripped = false;
                string tripReason = "";
                string limitDescription = "";

                // 1. Ani Aşırı Akım / Kısa Devre Koruması (Instantaneous Overcurrent)
                if (forwardCurrent >= instantCurrentLimit)
                {
                    breakerTripped = true;
                    tripMeasuredCurrent = forwardCurrent;
                    tripReason = $"Ani Aşırı Akım / Kısa Devre Koruması Açtı: Akım ({forwardCurrent:0.0} A) >= Sınır ({instantCurrentLimit:0} A) [Anlık Tepe]";
                    limitDescription = $"{instantCurrentLimit:0} A (Anlık)";
                }

                // 2. di/dt Akım Eğim Koruması (Rate of Rise Protection)
                if (!breakerTripped && _previousCurrents.TryGetValue(substation, out double prevCurrent) && dt > 0)
                {
                    double diDt = (forwardCurrent - prevCurrent) / dt;
                    if (diDt >= diDtLimit && forwardCurrent > continuousCurrentLimit)
                    {
                        breakerTripped = true;
                        tripMeasuredCurrent = forwardCurrent;
                        tripReason = $"di/dt Eğim Koruması Açtı: Akım Değişim Hızı ({diDt:0.0} A/s) >= Sınır ({diDtLimit:0} A/s) [Hat Arızası]";
                        limitDescription = $"{diDtLimit:0} A/s";
                    }
                }
                _previousCurrents[substation] = forwardCurrent;

                // 3. Yüksek Aşırı Akım Koruması (High Overcurrent with Time Delay)
                if (!breakerTripped)
                {
                    if (forwardCurrent >= highCurrentLimit)
                    {
                        double time = _overHighCurrentSeconds.GetValueOrDefault(substation) + dt;
                        _overHighCurrentSeconds[substation] = time;
                        if (time >= highDelay)
                        {
                            breakerTripped = true;
                            tripMeasuredCurrent = forwardCurrent;
                            tripReason = $"Yüksek Aşırı Akım Koruması Açtı: Akım ({forwardCurrent:0.0} A) >= Sınır ({highCurrentLimit:0} A), {time:0.0} s süreyle (Gecikme: {highDelay:0.0} s)";
                            limitDescription = $"{highCurrentLimit:0} A ({highDelay:0.0} s)";
                        }
                    }
                    else
                    {
                        _overHighCurrentSeconds[substation] = 0;
                    }
                }

                // 4. Sürekli Aşırı Akım Koruması (Continuous Thermal Overcurrent with Time Delay)
                if (!breakerTripped)
                {
                    if (forwardCurrent >= continuousCurrentLimit)
                    {
                        double time = _overContinuousCurrentSeconds.GetValueOrDefault(substation) + dt;
                        _overContinuousCurrentSeconds[substation] = time;
                        if (time >= continuousDelay)
                        {
                            breakerTripped = true;
                            tripMeasuredCurrent = forwardCurrent;
                            tripReason = $"Sürekli Aşırı Akım Koruması Açtı: Akım ({forwardCurrent:0.0} A) >= Sınır ({continuousCurrentLimit:0} A), {time:0.0} s süreyle (Gecikme: {continuousDelay:0.0} s)";
                            limitDescription = $"{continuousCurrentLimit:0} A ({continuousDelay:0.0} s)";
                        }
                    }
                    else
                    {
                        _overContinuousCurrentSeconds[substation] = Math.Max(0, _overContinuousCurrentSeconds.GetValueOrDefault(substation) - dt);
                    }
                }

                // 5. Ters Akım Koruması (Reverse Current Protection)
                if (!breakerTripped)
                {
                    if (current <= -reverseCurrentLimit)
                    {
                        double time = _reverseCurrentSeconds.GetValueOrDefault(substation) + dt;
                        _reverseCurrentSeconds[substation] = time;
                        if (time >= reverseDelay)
                        {
                            breakerTripped = true;
                            tripMeasuredCurrent = current;
                            tripReason = $"Ters Akım Koruması Açtı: Doğrultucuya Dönen Ters Akım ({Math.Abs(current):0.0} A) >= Sınır ({reverseCurrentLimit:0} A), {time:0.0} s süreyle (Gecikme: {reverseDelay:0.0} s)";
                            limitDescription = $"-{reverseCurrentLimit:0} A ({reverseDelay:0.0} s)";
                        }
                    }
                    else
                    {
                        _reverseCurrentSeconds[substation] = 0;
                    }
                }

                // 6. Düşük Bara Gerilimi Koruması (Undervoltage Protection under load)
                if (!breakerTripped)
                {
                    if (voltage <= undervoltageLimit && forwardCurrent > 50)
                    {
                        double time = _undervoltageSeconds.GetValueOrDefault(substation) + dt;
                        _undervoltageSeconds[substation] = time;
                        if (time >= undervoltageDelay)
                        {
                            breakerTripped = true;
                            tripMeasuredCurrent = forwardCurrent;
                            tripReason = $"Düşük Bara Gerilimi Koruması Açtı: Gerilim ({voltage:0.0} V) <= Sınır ({undervoltageLimit:0} V), {time:0.0} s süreyle (Gecikme: {undervoltageDelay:0.0} s)";
                            limitDescription = $"{undervoltageLimit:0} V ({undervoltageDelay:0.0} s)";
                        }
                    }
                    else
                    {
                        _undervoltageSeconds[substation] = 0;
                    }
                }

                if (breakerTripped)
                {
                    substation.DcKesiciAcik = true;
                    substation.Durum = "DC KESİCİ AÇILDI";
                    substation.DcKesiciAcmaNedeni = tripReason;
                    substation.DcKesiciAcmaZamaniS = SafeRound(_simTotalElapsed, 1);
                    substation.IsOutOfSpec = true;
                    substation.NeedsLimitReview = true;
                    substation.LimitStatus = "DC KESİCİ AÇIK";
                    _outOfServiceSubstations.Add(substation.Ad);

                    // Çıkış değerlerini güvenle sıfırla
                    substation.AnlikGucKw = 0;
                    substation.AnlikAkimA = 0;
                    substation.AnlikGerilimV = 0;
                    substation.BeslenenTrenSayisi = 0;
                    substation.AnlikDogrultucuGucKw = 0;
                    substation.AnlikDogrultucuAkimiA = 0;
                    substation.AnlikKopruDogrultucuGucuKw = 0;
                    substation.AnlikKopruDogrultucuAkimiA = 0;
                    substation.AnlikDcDalgalanmaFrekansiHz = 0;
                    substation.AnlikRejeneratifDcGucKw = 0;
                    substation.AnlikAcGucKw = 0;
                    substation.AnlikAcGorunurGucKva = 0;
                    substation.AnlikAcAkimiA = 0;
                    substation.TrafoYuklenmeYuzdesi = 0;
                    substation.AnlikDogrultucuKaybiKw = 0;
                    substation.AnlikTrafoKaybiKw = 0;
                    substation.YuklenmeYuzdesi = 0;

                    int currentSecond = (int)Math.Round(_simTotalElapsed);
                    string trainStatesSummary = BuildTrainStatesSummary();
                    var tripEvent = new BreakerTripEvent(
                        SequenceNumber: _breakerTrips.Count + 1,
                        TimeSecond: currentSecond,
                        TimeFormatted: TimeSpan.FromSeconds(_simTotalElapsed).ToString(@"hh\:mm\:ss"),
                        SubstationName: substation.Ad,
                        PositionM: substation.DilasKonumuH1,
                        StationName: substation.Istasyon,
                        TripReason: tripReason,
                        CurrentA: SafeRound(tripMeasuredCurrent, 1),
                        VoltageV: SafeRound(voltage, 1),
                        LimitThreshold: limitDescription,
                        TrainStatesSummary: trainStatesSummary);

                    _breakerTrips.Add(tripEvent);
                    BreakerTripped?.Invoke(tripEvent);
                }
            }
        }

        private string BuildTrainStatesSummary()
        {
            if (_data.Trenler.Count == 0)
            {
                return "Hatta tren yok";
            }

            var parts = new string[_data.Trenler.Count];
            for (int i = 0; i < _data.Trenler.Count; i++)
            {
                var t = _data.Trenler[i];
                parts[i] = $"{t.TrenAdi} [{t.HatTipi}]: {t.Konum:0} m (KM {t.Konum / 1000.0:0.000}) - {t.IsletimDurumu} ({t.AnlikHiz:0.0} km/h)";
            }

            return string.Join(" | ", parts);
        }

        private void UpdateTrainLimitStatus(
            TrenKonumu train,
            double minimumOperatingVoltage,
            double maximumOperatingVoltage)
        {
            if (!train.IsDispatched)
            {
                train.IsOutOfSpec = false;
                train.NeedsLimitReview = false;
                train.LimitStatus = "SEFER BEKLİYOR";
                return;
            }

            var violations = new List<string>();
            double minimumAcceleration = _data.Tren.MaksIvmelenme > 0 ? _data.Tren.MaksIvmelenme : 1.1;
            double maximumDeceleration = _data.Tren.MaksFrenlemeIvmesi > 0 ? _data.Tren.MaksFrenlemeIvmesi : 1.1;
            double maximumOperatingSpeed = _data.Tren.MaksIsletmeHizi > 0 ? _data.Tren.MaksIsletmeHizi : 80.0;

            if (train.KatenerGerilimiV < minimumOperatingVoltage)
            {
                violations.Add("İŞLETME GERİLİMİ DÜŞÜK");
            }
            if (train.KatenerGerilimiV > maximumOperatingVoltage)
            {
                violations.Add("AZAMİ GERİLİM AŞILDI");
            }
            if (train.AnlikHiz > maximumOperatingSpeed)
            {
                violations.Add("İŞLETME HIZI AŞILDI");
            }
            if (train.Ivme > minimumAcceleration || train.Ivme < -maximumDeceleration)
            {
                violations.Add("İVME SINIRI AŞILDI");
            }

            train.IsOutOfSpec = violations.Count > 0;
            train.NeedsLimitReview = false;
            train.LimitStatus = train.IsOutOfSpec
                ? string.Join("; ", violations)
                : "UYGUN";
        }

        private void UpdateSubstationLimitStatus(
            TrafoMerkezi substation,
            double voltage,
            double loadPercent,
            double dt,
            double minimumOperatingVoltage,
            double maximumOperatingVoltage)
        {
            double elapsed = Math.Max(0, dt);
            double over150Seconds = loadPercent > 150
                ? _over150PercentLoadSeconds.GetValueOrDefault(substation) + elapsed
                : 0;
            double over300Seconds = loadPercent > 300
                ? _over300PercentLoadSeconds.GetValueOrDefault(substation) + elapsed
                : 0;
            _over150PercentLoadSeconds[substation] = over150Seconds;
            _over300PercentLoadSeconds[substation] = over300Seconds;

            var violations = new List<string>();
            if (voltage < minimumOperatingVoltage)
            {
                violations.Add("BARA GERİLİMİ DÜŞÜK");
            }
            if (voltage > maximumOperatingVoltage)
            {
                violations.Add("AZAMİ BARA GERİLİMİ AŞILDI");
            }
            if (over300Seconds > 60)
            {
                violations.Add("TRAFO/DOĞRULTUCU %300 YÜK SINIRI 1 DAKİKADAN UZUN AŞILDI");
            }
            if (over150Seconds > 7200)
            {
                violations.Add("TRAFO/DOĞRULTUCU %150 YÜK SINIRI 2 SAATTEN UZUN AŞILDI");
            }

            substation.IsOutOfSpec = violations.Count > 0;
            substation.NeedsLimitReview = !substation.IsOutOfSpec &&
                (loadPercent > 100 || over150Seconds > 0 || over300Seconds > 0);

            if (substation.IsOutOfSpec)
            {
                substation.LimitStatus = string.Join("; ", violations);
            }
            else if (over300Seconds > 0)
            {
                substation.LimitStatus = "DUTY SINIRI: %300 YÜKTE 1 DAKİKA";
            }
            else if (over150Seconds > 0)
            {
                substation.LimitStatus = "DUTY SINIRI: %150 YÜKTE 2 SAAT";
            }
            else if (loadPercent > 100)
            {
                substation.LimitStatus = "ANMA GÜCÜ ÜSTÜ; RMS/DUTY KONTROLÜ";
            }
            else
            {
                substation.LimitStatus = "UYGUN";
            }
        }

        private double CalculateResistanceKn(TrenKonumu train, double trainWeightTon, double speedKmh)
        {
            // double davisA = _data.Tren.DavisA > 0 ? _data.Tren.DavisA : 2.5;
            // double davisB = _data.Tren.DavisB > 0 ? _data.Tren.DavisB : 0.03;
            // double davisC = _data.Tren.DavisC > 0 ? _data.Tren.DavisC : 0.004;
            double davisA = _data.Tren.DavisA > 0 ? _data.Tren.DavisA : 0.0;
            double davisB = _data.Tren.DavisB > 0 ? _data.Tren.DavisB : 0.0;
            double davisC = _data.Tren.DavisC > 0 ? _data.Tren.DavisC : 0.0;
            double davisKn = SimulationFormulas.DavisResistanceKn(
                trainWeightTon,
                speedKmh,
                davisA,
                davisB,
                davisC);

            var localGradient = _data.HatEgimleri.FirstOrDefault(gradient =>
                gradient.HatTipi == train.HatTipi &&
                train.Konum >= gradient.Baslangic &&
                train.Konum <= gradient.Bitis);
            double gradientKn = localGradient is null
                ? 0
                : SimulationFormulas.GradeForceKn(
                    trainWeightTon,
                    localGradient.EgimYuzdesi,
                    train.Yon);

            var localCurve = _data.HatKurplari.FirstOrDefault(curve =>
                curve.HatTipi == train.HatTipi &&
                train.Konum >= curve.Baslangic &&
                train.Konum <= curve.Bitis);
            double curveKn = localCurve is not null && localCurve.Yaricap > 55
                ? SimulationFormulas.CurveResistanceKn(trainWeightTon, localCurve.RocklDirenci)
                : 0;

            return SimulationFormulas.TotalResistanceKn(davisKn, gradientKn, curveKn);
        }

        private static void ApplyAcceleration(TrenKonumu train, double accelerationMps2, double elapsedSeconds)
        {
            double previousSpeed = train.AnlikHiz;
            train.AnlikHiz = Math.Max(
                0,
                previousSpeed +
                SimulationFormulas.SpeedRateKmhPerSecond(accelerationMps2) * elapsedSeconds);
            train.Ivme = SimulationFormulas.AccelerationFromSpeedChangeMps2(
                train.AnlikHiz - previousSpeed,
                elapsedSeconds);
        }

        private TrainPowerDemand CreatePowerDemand(
            TrenKonumu train,
            double trainWeightTon,
            double effectiveTrainMassTon,
            double auxiliaryPowerKw)
        {
            double resistanceKn = CalculateResistanceKn(train, trainWeightTon, train.AnlikHiz);

            if (train.Durum.StartsWith("BOŞTA SEYİR", StringComparison.Ordinal) ||
                train.Durum.StartsWith("İSTASYONDA", StringComparison.Ordinal) ||
                !train.IsDispatched)
            {
                return new TrainPowerDemand(0, 0, 0, auxiliaryPowerKw);
            }

            var requiredEfforts = SimulationFormulas.RequiredEffortsKn(
                effectiveTrainMassTon,
                train.Ivme,
                resistanceKn);
            double regenerativeEffortKn = train.AnlikHiz >= MechanicalBrakeTransitionSpeedKmh
                ? requiredEfforts.BrakingEffortKn
                : 0;
            return new TrainPowerDemand(
                requiredEfforts.TractionEffortKn,
                regenerativeEffortKn,
                requiredEfforts.BrakingEffortKn,
                auxiliaryPowerKw);
        }

        private static string DetermineOperatingMode(
            TrainElectricalState state,
            TrainPowerFlow flow)
        {
            TrenKonumu train = state.Train;
            if (train.Durum.StartsWith("İSTASYONDA", StringComparison.Ordinal))
            {
                return "İSTASYONDA";
            }

            if (train.Durum.StartsWith("FRENLİYOR", StringComparison.Ordinal))
            {
                if (flow.RegenerativeEffortKn > 0.1 &&
                    flow.MechanicalBrakeEffortKn > 0.1)
                {
                    return "REJENERATİF + MEKANİK FREN";
                }

                if (flow.MechanicalBrakeEffortKn > 0.1)
                {
                    return "MEKANİK FREN";
                }

                if (flow.RegenerativePowerKw > 0.1)
                {
                    return flow.NetPowerKw < -0.1
                        ? "REJENERATİF FREN (KATENERE VERİYOR)"
                        : flow.NetPowerKw > 0.1
                            ? "REJENERATİF FREN + GÜÇ ÇEKİŞİ"
                            : "REJENERATİF FREN";
                }

                return "MOTOR FRENİ";
            }

            if (state.Feeds.Count == 0)
            {
                return "BESLEME YOK";
            }

            if (train.Durum.StartsWith("BOŞTA SEYİR", StringComparison.Ordinal))
            {
                return flow.NetPowerKw > 0.1
                    ? "COASTING + AUX GÜÇ"
                    : "COASTING";
            }

            if (flow.TractionEffortKn > 0.1)
            {
                return "KATENERDEN GÜÇ ÇEKİYOR";
            }

            return flow.NetPowerKw > 0.1
                ? "AUX GÜÇ İÇİN KATENERDEN ÇEKİYOR"
                : "COASTING";
        }

        private TrainPowerFlow CalculatePowerFlow(
            TrainElectricalState state,
            double voltageV,
            double efficiency)
        {
            if (state.Feeds.Count == 0 || voltageV <= 0)
            {
                return new TrainPowerFlow(
                    0,
                    0,
                    0,
                    0,
                    0,
                    state.Demand.RequiredBrakingEffortKn);
            }

            double speedMs = SimulationFormulas.SpeedMetersPerSecond(state.Train.AnlikHiz);
            double tractionForceKn = SimulationFormulas.LimitedEffortKn(
                state.Demand.TractionEffortKn,
                _data.Tren.MaximumTractionForceKn(
                    state.Train.AnlikHiz,
                    voltageV,
                    state.Demand.AuxiliaryPowerKw));
            double regenerativeForceKn = SimulationFormulas.LimitedEffortKn(
                state.Demand.RegenerativeEffortKn,
                _data.Tren.MaximumRegenerativeBrakeForceKn(state.Train.AnlikHiz, voltageV));

            double tractionPowerKw = speedMs > 0
                ? SimulationFormulas.TractionElectricalPowerKw(
                    tractionForceKn,
                    state.Train.AnlikHiz,
                    efficiency)
                : 0;
            double regenerativePowerKw = SimulationFormulas.RegenerativeElectricalPowerKw(
                regenerativeForceKn,
                state.Train.AnlikHiz,
                efficiency);
            double mechanicalBrakeForceKn = Math.Max(
                0,
                state.Demand.RequiredBrakingEffortKn - regenerativeForceKn);
            double netPowerKw = SimulationFormulas.NetPantographPowerKw(
                tractionPowerKw,
                state.Demand.AuxiliaryPowerKw,
                regenerativePowerKw);
            return new TrainPowerFlow(
                tractionForceKn,
                regenerativeForceKn,
                tractionPowerKw,
                regenerativePowerKw,
                netPowerKw,
                mechanicalBrakeForceKn);
        }

        private void UpdateMotionFromElectricalForces(
            TrenKonumu train,
            TrainPowerFlow flow,
            TrainPowerDemand demand,
            IReadOnlyDictionary<TrenKonumu, TrainMotionStart> motionStarts,
            double trainWeightTon,
            double effectiveTrainMassTon,
            double maximumLinePositionM,
            double elapsedSeconds)
        {
            if (elapsedSeconds <= 0 ||
                !motionStarts.TryGetValue(train, out TrainMotionStart? start) ||
                train.Yon != start.Direction ||
                effectiveTrainMassTon <= 0)
            {
                return;
            }

            double resistanceKn = CalculateResistanceKn(
                train,
                trainWeightTon,
                train.AnlikHiz);
            double actualAccelerationMps2 =
                (flow.TractionEffortKn -
                 flow.RegenerativeEffortKn -
                 flow.MechanicalBrakeEffortKn -
                 resistanceKn) /
                effectiveTrainMassTon;
            double actualSpeedKmh = Math.Max(
                0,
                start.SpeedKmh +
                SimulationFormulas.SpeedRateKmhPerSecond(actualAccelerationMps2) *
                elapsedSeconds);
            double distanceM = SimulationFormulas.DistanceMeters(
                (start.SpeedKmh + actualSpeedKmh) / 2.0,
                elapsedSeconds);

            train.AnlikHiz = actualSpeedKmh;
            train.Ivme = SimulationFormulas.AccelerationFromSpeedChangeMps2(
                actualSpeedKmh - start.SpeedKmh,
                elapsedSeconds);
            train.Konum = start.Direction == "ileri"
                ? Math.Clamp(start.PositionM + distanceM, 0, maximumLinePositionM)
                : Math.Clamp(start.PositionM - distanceM, 0, maximumLinePositionM);
            train.KatEdilenMesafeKm = start.DistanceKm +
                SimulationFormulas.MetersToKilometers(distanceM);

            if (demand.TractionEffortKn > flow.TractionEffortKn + 0.1 &&
                actualSpeedKmh < train.HedefHiz - SpeedControlHysteresisKmh)
            {
                train.Durum = "CER KUVVETİ/AKIMI SINIRLI";
            }
        }

        private void UpdateCatenarySectionMetrics()
        {
            foreach (KatenerSeksiyonu section in _data.KatenerSeksiyonlari)
            {
                double sectionStartM = Math.Min(section.BaslangicKm, section.BitisKm);
                double sectionEndM = Math.Max(section.BaslangicKm, section.BitisKm);
                bool includesLineEnd = sectionEndM >= _data.HatUzunlugu;
                TrenKonumu[] trains = _data.Trenler
                    .Where(train =>
                        train.IsDispatched &&
                        train.IsletimDurumu != "SEFER BEKLİYOR" &&
                        train.HatTipi == section.HatTipi &&
                        train.Konum >= sectionStartM &&
                        (train.Konum < sectionEndM ||
                         (includesLineEnd && train.Konum <= sectionEndM)))
                    .ToArray();

                section.AnlikToplamGucKw = Math.Round(
                    trains.Sum(train => train.AnlikPantografGucuKw),
                    1);
                section.AnlikToplamAkimA = Math.Round(
                    trains.Sum(train => train.AnlikPantografAkimiA),
                    1);
                section.OrtalamaGerilimV = trains.Length > 0
                    ? Math.Round(trains.Average(train => train.KatenerGerilimiV), 1)
                    : 0;
                section.AktifTrenSayisi = trains.Length;
            }
        }

        private IReadOnlyList<SubstationFeed> GetSubstationFeeds(TrenKonumu train)
        {
            double lineResistanceOhmPerMeter = SimulationFormulas.LineResistanceOhmPerMeter(
                _data.CerKatener.RijitKatenerKmDirenci,
                _data.CerKatener.NormalRayKmDirenci);
            var candidates = new List<(TrafoMerkezi Substation, double SourceResistance, double LineResistance, double Conductance)>();

            foreach (var substation in _data.TrafoMerkezleri)
            {
                if (_outOfServiceSubstations.Contains(substation.Ad))
                {
                    continue;
                }

                double substationPosition = train.HatTipi == "H2"
                    ? substation.DilasKonumuH2
                    : substation.DilasKonumuH1;
                double distanceM = Math.Abs(substationPosition - train.Konum);

                double transformerResistanceMilliOhm = substation.Direnc > 0
                    ? substation.Direnc
                    : _data.CerKatener.TrafoIcDirenci;
                double sourceResistanceOhm = SimulationFormulas.SourceResistanceOhm(
                    transformerResistanceMilliOhm,
                    substation.FiderKabloDirenci,
                    substation.GeriDonusKabloDirenci);
                double lineResistanceOhm = SimulationFormulas.LineResistanceOhm(
                    lineResistanceOhmPerMeter,
                    distanceM);
                candidates.Add((
                    substation,
                    sourceResistanceOhm,
                    lineResistanceOhm,
                    SimulationFormulas.BranchConductance(sourceResistanceOhm, lineResistanceOhm)));
            }

            double totalConductance = candidates.Sum(candidate => candidate.Conductance);
            return totalConductance <= 0
                ? Array.Empty<SubstationFeed>()
                : candidates.Select(candidate => new SubstationFeed(
                    candidate.Substation,
                    SimulationFormulas.FeedWeight(candidate.Conductance, totalConductance),
                    candidate.SourceResistance,
                    candidate.LineResistance)).ToArray();
        }

        private ElectricalSolution SolveElectricalNetwork(
            IReadOnlyList<TrainElectricalState> states,
            IReadOnlyDictionary<TrafoMerkezi, double> busVoltages,
            double maximumVoltage,
            double efficiency)
        {
            var trainVoltages = states.ToDictionary(
                state => state.Train,
                state => state.Feeds.Count == 0
                    ? 0
                    : state.Feeds.Sum(feed =>
                        feed.Weight * busVoltages.GetValueOrDefault(feed.Substation)));
            Dictionary<TrenKonumu, TrainPowerFlow> powerFlows = new();
            Dictionary<TrafoMerkezi, double> substationCurrents = new();

            for (int iteration = 0; iteration < 30; iteration++)
            {
                powerFlows = states.ToDictionary(
                    state => state.Train,
                    state => CalculatePowerFlow(state, trainVoltages[state.Train], efficiency));
                substationCurrents = CalculateSubstationCurrents(
                    states,
                    powerFlows,
                    trainVoltages);

                double maximumVoltageChange = 0;
                foreach (var state in states)
                {
                    double nextVoltage = CalculateTrainVoltage(
                        state,
                        powerFlows[state.Train],
                        trainVoltages[state.Train],
                        busVoltages,
                        maximumVoltage);
                    double relaxedVoltage = SimulationFormulas.RelaxedVoltageV(
                        trainVoltages[state.Train],
                        nextVoltage,
                        0.5);
                    maximumVoltageChange = Math.Max(
                        maximumVoltageChange,
                        Math.Abs(relaxedVoltage - trainVoltages[state.Train]));
                    trainVoltages[state.Train] = relaxedVoltage;
                }

                if (maximumVoltageChange < 0.05)
                {
                    break;
                }
            }

            powerFlows = states.ToDictionary(
                state => state.Train,
                state => CalculatePowerFlow(state, trainVoltages[state.Train], efficiency));
            substationCurrents = CalculateSubstationCurrents(
                states,
                powerFlows,
                trainVoltages);
            return new ElectricalSolution(powerFlows, trainVoltages, substationCurrents);
        }

        private Dictionary<TrafoMerkezi, double> CalculateSubstationCurrents(
            IReadOnlyList<TrainElectricalState> states,
            IReadOnlyDictionary<TrenKonumu, TrainPowerFlow> powerFlows,
            IReadOnlyDictionary<TrenKonumu, double> trainVoltages)
        {
            var currents = _data.TrafoMerkezleri
                .Where(substation => !_outOfServiceSubstations.Contains(substation.Ad))
                .ToDictionary(substation => substation, _ => 0.0);

            foreach (var state in states)
            {
                double voltage = trainVoltages[state.Train];
                if (voltage <= 0)
                {
                    continue;
                }

                double trainCurrent = SimulationFormulas.CurrentA(
                    powerFlows[state.Train].NetPowerKw,
                    voltage);
                foreach (var feed in state.Feeds)
                {
                    currents[feed.Substation] += trainCurrent * feed.Weight;
                }
            }

            return currents;
        }

        private static double CalculateTrainVoltage(
            TrainElectricalState state,
            TrainPowerFlow powerFlow,
            double previousVoltage,
            IReadOnlyDictionary<TrafoMerkezi, double> substationVoltages,
            double maximumVoltage)
        {
            if (state.Feeds.Count == 0)
            {
                return 0;
            }

            double trainCurrent = SimulationFormulas.CurrentA(powerFlow.NetPowerKw, previousVoltage);
            return SimulationFormulas.TrainVoltageV(
                state.Feeds
                    .Select(feed => (
                        feed.Weight,
                        substationVoltages.GetValueOrDefault(feed.Substation),
                        feed.LineResistanceOhm))
                    .ToArray(),
                trainCurrent,
                maximumVoltage);
        }
    }
}
