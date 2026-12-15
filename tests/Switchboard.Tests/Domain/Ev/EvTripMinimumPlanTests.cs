using Switchboard.Domain.Economics;
using Switchboard.Domain.Ev;
using Switchboard.Domain.Planning;
using static Switchboard.Tests.Support.PlannerFixtures;

namespace Switchboard.Tests.Domain.Ev;

/// <summary>
/// 2026-12-15, live: the winter reserve (floor 90 %) bought the morning peak (0.88) from 08:32 for a car back at 68-74 % from its morning drive, with an 18 km
/// trip at 14:00 that needs 22.5 points. The maintainer's rule since: a dearer zone brings the car only up to what the trip itself needs (the hybrid threshold,
/// the trip's points and the margin); the reserve and anything above it come from PV and the cheapest zone, or are left short. Through the real planner, on the
/// maintainer's weekday G13 in December (morning peak 07:00-13:00, off-peak 13:00-16:00 and at night, afternoon peak 16:00-21:00).
/// </summary>
public sealed class EvTripMinimumPlanTests
{
    private static readonly DateTimeOffset Departure = Local(2026, 12, 15, 14);

    // 18 km x 0.2255 kWh/km of 18 kWh = 22.55 points; with the hybrid threshold 25 and the margin 10 the trip itself needs 57.55 %.
    private const double KwhPerKm = 0.2255;
    private const double TripMinimumPercent = 57.55;

    // The go-e of the fixture draws at most 2.99 kW: the half hour of off-peak before the car must be ready (13:00-13:30) holds 1.495 kWh.
    private const double CheapBeforeReadyKwh = 1.495;

    private static (PlanInput Input, PlanSnapshot Plan) PlanAt(DateTimeOffset now, double soc)
    {
        var composition = EvComposer.Compose(new EvComposerInput
        {
            Now = now,
            Zone = Warsaw,
            Device = Car,
            CapacityKwh = EvTestParameters.CapacityKwh,
            Parameters = EvTestParameters.Defaults with { FloorPercent = 90 },
            Mode = EvMode.Auto,
            Plugged = true,
            SocPercent = soc,
            KwhPerKm = KwhPerKm,
            HybridThresholdPercent = 25,
            NextTrip = new Trip("Odbiór dzieci", Departure, 18),
            IsHoliday = _ => false,
            CheapZone = "offpeak",
        });

        // The grid is cut where the goals are due and must be ready, as the planner service cuts it (13:00-13:30 is a slot of its own).
        var requests = composition.Goals.Select(g => g.Request).ToList();
        var cuts = requests.Where(r => r.Deadline is not null).SelectMany(r => new[] { r.UsableDeadline!.Value, r.Deadline!.Value }).ToList();
        var grid = SlotGrid.Build(now, now + TimeSpan.FromHours(24), TimeSpan.FromHours(1), Warsaw, cuts);
        var inputs = Custom(now, 24, i => TimeZoneInfo.ConvertTime(grid.Slots[i].Start, Warsaw).Hour switch
        {
            >= 7 and < 13 => ("morning_peak", 0.88, 0.35, 0),
            >= 16 and < 21 => ("afternoon_peak", 1.45, 0.35, 0),
            _ => ("offpeak", 0.60, 0.35, 0),
        }, cuts);
        var input = Input(now, inputs, [Charger(SourceSet.PvOnly)], requests, Capacity(5000));
        return (input, Solve(input));
    }

    private static double ZoneKwh(PlanSnapshot plan, string zone) =>
        plan.Device(Car)!.Entries
            .Where(e => e.Want is PlanWant.Run or PlanWant.Urgent && e.Class is EnergySource.Grid && plan.Slots.Single(s => s.Slot.Start == e.Start).Zone == zone)
            .Sum(e => e.EnergyKwh);

    [Theory]
    [InlineData(9)]
    [InlineData(12)]
    public void A_car_that_already_holds_what_the_trip_needs_waits_for_the_cheap_zone_and_leaves_the_reserve_short(int hour)
    {
        // At 09:00 the reserve escalated before (the live plan bought 3.2 kWh at 0.88); at 12:00 it is past its latest grid start, which runs it from now: still
        // only off-peak energy, the rest of the reserve and the trip's top points are a reported shortfall, never the peak.
        var (input, plan) = PlanAt(Local(2026, 12, 15, hour), soc: 74);

        Assert.Equal(0, ZoneKwh(plan, "morning_peak"), 9);
        Assert.Equal(CheapBeforeReadyKwh, ZoneKwh(plan, "offpeak"), 6);
        Assert.True(plan.Device(Car)!.Goals.Sum(g => g.ShortfallKwh) > 0);
        Assert.Empty(PlanVerifier.Verify(input, plan));
    }

    [Theory]
    [InlineData(9)]
    [InlineData(12)]
    public void A_car_below_what_the_trip_needs_takes_from_the_peak_only_what_the_cheap_zone_cannot_bring_by_the_ready_moment(int hour)
    {
        // 45 % to 57.55 % is 12.55 points of 18 kWh with 10 % loss = 2.4849 kWh; the off-peak half hour brings 1.495 of it, the peak the remaining 0.9899.
        // The reserve above 57.55 % stays off the peak. At 12:00 the reserve is past its latest grid start and runs from now: the cheap half hour still counts.
        var (input, plan) = PlanAt(Local(2026, 12, 15, hour), soc: 45);

        var tripMinimumKwh = (TripMinimumPercent - 45) / 100 * EvTestParameters.CapacityKwh * 1.10;
        Assert.Equal(tripMinimumKwh - CheapBeforeReadyKwh, ZoneKwh(plan, "morning_peak"), 6);
        Assert.Equal(CheapBeforeReadyKwh, ZoneKwh(plan, "offpeak"), 6);
        Assert.Empty(PlanVerifier.Verify(input, plan));
    }
}
