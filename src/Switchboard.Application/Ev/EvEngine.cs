using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Switchboard.Application.Configuration;
using Switchboard.Application.Dispatch;
using Switchboard.Application.Options;
using Switchboard.Application.Planning;
using Switchboard.Application.Presentation;
using Switchboard.Application.Signals;
using Switchboard.Domain.Devices;
using Switchboard.Domain.Dispatch;
using Switchboard.Domain.Economics;
using Switchboard.Domain.Ev;
using Switchboard.Domain.Planning;
using Switchboard.Domain.Units;

namespace Switchboard.Application.Ev;

/// <summary>
/// Computes the EV module's offer (EV-06, docs/EV.md S5): reads the EV inputs, the charger's power and the planner's notes, keeps the SoC estimate, the learned
/// consumption and the frozen trip target, persists what must survive a restart in <c>ev.json</c> and asks <see cref="EvComposer"/> for the goals. It holds no
/// clock (the caller passes <c>now</c>) and no command port, override or guard type; it is called from one loop (<see cref="EvSnapshotKeeper"/>), never from the
/// guard's thread. A failure throws to that loop, which publishes it as a failure (the goals are then missing, not stale).
/// </summary>
public sealed class EvEngine(
    IEvInputSource inputs,
    IPresentationSource presentation,
    PlanHolder plans,
    IPresentationStore<EvState> store,
    Func<DeviceName, bool> manualGoalActive,
    SignalClock clock,
    IOptions<StatisticsOptions> options,
    ILogger<EvEngine> logger,
    EvManualState? manualState = null)
{
    private readonly TimeSpan _maxGap = options.Value.MaxIntegrationGap;
    private readonly EvManualState _manual = manualState ?? new EvManualState();
    private EvState? _state;
    private SocEstimatorState _estimator = SocEstimatorState.Empty;
    private (DateTimeOffset At, double Watts)? _held;
    private bool _offBefore;
    private Trip? _lastTrip;
    private bool _saveFailing;

    /// <summary>The offer at <paramref name="now"/>; null without a valid configuration that holds an <c>ev:</c> section.</summary>
    public EvSnapshot? Compute(DateTimeOffset now)
    {
        var view = inputs.Current;
        if (view.Configuration?.Configuration is not { Ev: { } ev } configuration)
        {
            Forget();
            return null;
        }

        var p = configuration.Control.Ev;
        var state = _state ??= Restore();
        var ev1 = view.Inputs;

        // The user's side (mode, charge-now) lives in EvManualState, where the API and the MQTT entities change it; this loop is the one writer of ev.json, so it
        // takes the change here and persists it below. A charge-now that ran out, or whose manual goal has ended (target reached, unplugged, cancelled), ends.
        _manual.Seed(state.Mode, state.ChargeNow, state.Hold);
        // The manual goal is read inside the atomic update, never before it: a charge-now that begins (goal first, then the state) between a read here and the
        // update must not be cleared on the strength of a goal that did not exist yet.
        _manual.Update(m => m.ChargeNow is { } running && (now >= running.ExpiresAt || !manualGoalActive(ev.Device)) ? m with { ChargeNow = null } : m);
        // A "don't charge now" ends at its time or when the car is unplugged (an unknown plugged state ends nothing): the next plug-in is the module's again.
        var unplugged = ev1.Plugged.Configured && ev1.IsPlugged == false;
        _manual.Update(m => m.Hold is { } hold && (now >= hold.ExpiresAt || unplugged) ? m with { Hold = null } : m);
        var manualGoal = manualGoalActive(ev.Device);
        var manual = _manual.Current;
        var dirty = false;
        if (manual.Mode != state.Mode || manual.ChargeNow != state.ChargeNow || manual.Hold != state.Hold)
        {
            state = state with { Mode = manual.Mode, ChargeNow = manual.ChargeNow, Hold = manual.Hold };
            dirty = true;
        }

        var plugged = !ev1.Plugged.Configured ? true : ev1.IsPlugged;
        var couldFlow = CouldFlow(plugged, ev.Device, now);
        var charger = ChargerStep(presentation.Power, now, ev.Device, couldFlow);

        var reading = ev1.SocPercent is { } percent && ev1.Soc.ReadAt is { } reportedAt ? new SocReading(percent, reportedAt) : null;
        var step = SocEstimator.Step(_estimator, reading, charger.Energy, now, ev.CapacityKwh, p);
        _estimator = step.State;

        // A changed hybrid threshold or source drops what was learned with the old one at once, so the planner never plans with it again.
        var source = ev.Consumption is null ? KwhPerKmSource.SocAndRange : KwhPerKmSource.Sensor;
        var learned = KwhPerKmLearner.Align(state.Learned, ev.HybridThresholdPercent, source);
        if (learned != state.Learned)
        {
            state = state with { Learned = learned };
            dirty = true;
        }

        var charging = couldFlow && !(charger.Energy.Fresh && charger.Watts <= 0);
        var outcome = source == KwhPerKmSource.Sensor
            ? KwhPerKmLearner.LearnReported(learned, new EvReportedConsumption(ev1.ConsumptionKwhPerKm, ev1.Consumption.ReadAt), p.Learn)
            : KwhPerKmLearner.Learn(
                learned,
                new EvConsumptionObservation(ev1.SocPercent, ev1.Soc.ReadAt, ev1.RangeKm, ev1.Range.ReadAt, charging),
                ev.CapacityKwh,
                ev.HybridThresholdPercent,
                p.Learn);
        if (outcome.Accepted is not null)
        {
            state = state with { Learned = outcome.State };
            dirty = true;
        }

        var kwhPerKm = KwhPerKmLearner.Current(state.Learned, p.FallbackKwhPerKm, p.Learn);
        var kwhPerKmSource = KwhPerKmLearner.CurrentSource(state.Learned, p.Learn);
        var next = NextTrip(ev1, now, p.MaxTripKm);
        var planner = configuration.Planner;
        var economics = configuration.Economics;
        var holidays = economics?.Holidays ?? HolidayCalendar.Empty;
        var composition = EvComposer.Compose(new EvComposerInput
        {
            Now = now,
            Zone = clock.Time.LocalTimeZone,
            Device = ev.Device,
            CapacityKwh = ev.CapacityKwh,
            Parameters = p,
            Mode = state.Mode,
            Hold = state.Hold is not null,
            ManualGoalActive = manualGoal,
            Plugged = plugged,
            SocPercent = step.Estimate.Percent,
            FloorSocPercent = step.Estimate.FloorPercent,
            ReportedSocPercent = step.State.AnchorPercent,
            KwhPerKm = kwhPerKm,
            HybridThresholdPercent = ev.HybridThresholdPercent,
            NextTrip = next,
            Frozen = state.LastTrip?.ToFrozen(),
            LastFullAt = state.LastFullAt,
            IsHoliday = holidays.IsHoliday,
            CheapZone = CheapZone(ev, economics),
            CalendarUnavailable = ev1.Calendar.Configured && !ev1.Calendar.IsFresh,
            // The range matters only while consumption is learned from it.
            RangeUnusable = source == KwhPerKmSource.SocAndRange && ev1.Range.Configured && ev1.RangeKm is not > 0,
            ForecastMissing = planner is not null && plans.Current.Notes.Contains(PlanNote.PvForecastMissing),
            DispatchOff = planner is null || planner.Dispatch == PlannerDispatchMode.Off,
            PlanHorizon = configuration.Control.Planner.Horizon,
        });

        if (composition.Frozen is { } frozen && (state.LastTrip is null || EvLastTrip.From(frozen) != state.LastTrip))
        {
            state = state with { LastTrip = EvLastTrip.From(frozen) };
            dirty = true;
        }

        if (composition.WeeklyFullReached)
        {
            state = state with { LastFullAt = now };
            dirty = true;

            // A requested full charge is one-off: it is done once the car is full, and the module is back to its own rules.
            if (state.Mode == EvMode.FullCharge)
            {
                _manual.Update(m => m.Mode == EvMode.FullCharge ? m with { Mode = EvMode.Auto } : m);
                state = state with { Mode = EvMode.Auto };
            }
        }

        _state = state;
        if (dirty)
        {
            Save(state);
        }

        return new EvSnapshot(
            now,
            now + p.SnapshotMaxAge,
            ev.Device,
            composition,
            step.Estimate.Percent,
            step.Estimate.Gap,
            step.Estimate.GapSince,
            kwhPerKm,
            next,
            state.Mode,
            ev1.Plugged.Configured && ev1.IsPlugged is null,
            state.LastFullAt,
            plugged,
            step.Estimate.Gap == SocEstimateGap.InvalidCapacity ? null : step.State.AnchorPercent ?? 0)
        {
            KwhPerKmSource = kwhPerKmSource,
        };
    }

    private Trip? NextTrip(EvInputs ev, DateTimeOffset now, double maxTripKm)
    {
        if (!ev.Calendar.Configured)
        {
            _lastTrip = null;
            return null;
        }

        if (ev.Calendar.IsFresh)
        {
            _lastTrip = TripParser.Assess(ev.CalendarEvent, now, maxTripKm).Next;
            return _lastTrip;
        }

        // Calendar unavailable: the last parsed trip stands until its start, and no new one is learned.
        return _lastTrip is { } trip && trip.Start > now ? trip : null;
    }

    /// <summary>The lowest zone price of the tariff unless the section names a zone; zone names are configuration, never code.</summary>
    private static string? CheapZone(EvDefinition ev, EconomicsDefinition? economics) =>
        ev.CheapZone ?? (economics?.Tariff as ZonedPrice)?.Zones.OrderBy(z => z.Price).ThenBy(z => z.Id, StringComparer.Ordinal).Select(z => z.Id).FirstOrDefault();

    /// <summary>
    /// Whether energy could have flowed into the car since the previous computation: not while it is unplugged, and not while the guard's step reported the
    /// charger off now and at the previous computation (a charger held off delivers nothing, so a gap in the power picture, such as a meter outage, hides no
    /// energy). An unknown plugged or charger state, and a step older than the integration gap, could have let energy through.
    /// </summary>
    private bool CouldFlow(bool? plugged, DeviceName device, DateTimeOffset now)
    {
        var off = presentation.LastStep is { Evaluation: var evaluation } && now - evaluation.At <= _maxGap
            && evaluation.Setup?.Device(device) is { } spec
            && evaluation.Envelope.Device(device)?.Reported is { } reported
            && DeviceLevels.IsOff(spec, reported);
        var could = plugged != false && !(off && _offBefore);
        _offBefore = off;
        return could;
    }

    /// <summary>
    /// The energy the charger drew since the previous step, at the power that step held (as the goal ledger counts), and whether its data is usable. A step
    /// older than the integration gap, a power of unknown source and an invalid power picture are not data: nothing is guessed.
    /// </summary>
    private (ChargerEnergy Energy, double Watts) ChargerStep(PowerView? view, DateTimeOffset now, DeviceName device, bool couldFlow)
    {
        var power = view is { DataValid: true } ? view.Devices.FirstOrDefault(d => d.Device == device) : null;
        if (view is null || power is not { Total: { } total, Source: not PowerSource.Unknown } || now - view.EvaluatedAt > _maxGap)
        {
            _held = null;
            return (new ChargerEnergy(0, false, couldFlow), 0);
        }

        var watts = Math.Max(0, total.Value);
        var maxW = MaxWatts(view, device);
        if (_held is not { } held)
        {
            _held = (view.EvaluatedAt, watts);
            return (new ChargerEnergy(0, true, couldFlow, maxW), watts);
        }

        if (view.EvaluatedAt <= held.At)
        {
            return (new ChargerEnergy(0, true, couldFlow, maxW), watts);
        }

        var elapsed = view.EvaluatedAt - held.At;
        _held = (view.EvaluatedAt, watts);
        return elapsed > _maxGap
            ? (new ChargerEnergy(0, false, couldFlow), watts)
            : (new ChargerEnergy((new Watts(held.Watts) * elapsed).Value, true, couldFlow, maxW), watts);
    }

    /// <summary>
    /// The charger's highest power (W): its top level as the guard's setup declares it, at the highest phase voltage of the power picture. It bounds what a
    /// gap in the charger's data can have hidden; null without a guard step that knows the device.
    /// </summary>
    private double? MaxWatts(PowerView view, DeviceName device) =>
        presentation.LastStep?.Evaluation.Setup?.Device(device) is { } spec && !view.Phases.IsDefaultOrEmpty
            ? DeviceLevels.Total(spec, DeviceLevels.Max(spec)) * view.Phases.Max(p => p.Voltage.Value)
            : null;

    private EvState Restore()
    {
        try
        {
            return store.Load().State ?? EvState.Default;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "ev.json could not be read; the EV module starts from its defaults");
            return EvState.Default;
        }
    }

    private void Save(EvState state)
    {
        try
        {
            store.Save(state);
            _saveFailing = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!_saveFailing)
            {
                logger.LogWarning(ex, "ev.json could not be written; what the EV module learned is kept in memory only");
                _saveFailing = true;
            }
        }
    }

    // Without an ev: section nothing is estimated; the persisted state is kept for when the section returns.
    private void Forget()
    {
        _estimator = SocEstimatorState.Empty;
        _held = null;
        _offBefore = false;
        _lastTrip = null;
    }
}
