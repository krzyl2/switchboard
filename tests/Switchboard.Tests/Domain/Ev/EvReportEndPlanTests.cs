using Switchboard.Domain.Economics;
using Switchboard.Domain.Ev;
using Switchboard.Domain.Goals;
using Switchboard.Domain.Planning;
using static Switchboard.Tests.Support.PlannerFixtures;

namespace Switchboard.Tests.Domain.Ev;

/// <summary>
/// 2026-12-17: the trip and the weekly full charge end on the car's own report (BYD: a full AC charge at least once a week, the cells balanced at its end).
/// Live 2026-12-07 a trip clamped to 100 % ended as <c>goal_met</c> at a reported 97 %: the estimate (the last report plus the charger's energy) runs ahead of
/// the car near full. Through the real planner, on the maintainer's G13 (morning peak 07:00-13:00, afternoon peak 16:00-21:00, off-peak otherwise) with the
/// winter floor of 90 %: with the estimate at 100 % and the report at 97 % the plan still places the last 3 points in the cheap zone and keeps the goal open;
/// once the car reports 100 % the goal is done.
/// </summary>
public sealed class EvReportEndPlanTests
{
    // 3 points of 18 kWh with 10 % loss.
    private const double LastPointsKwh = 3 / 100.0 * 18 * 1.10;

    private static PlanSnapshot PlanAt(DateTimeOffset now, double reported, Trip? trip = null)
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
            SocPercent = 100,
            ReportedSocPercent = reported,
            KwhPerKm = 0.2255,
            HybridThresholdPercent = 25,
            NextTrip = trip,
            IsHoliday = _ => false,
            CheapZone = "offpeak",
        });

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
        var plan = Solve(input);
        Assert.Empty(PlanVerifier.Verify(input, plan));
        return plan;
    }

    private static double GridKwh(PlanSnapshot plan, DateTimeOffset before, string zone) =>
        plan.Device(Car)!.Entries
            .Where(e => e.Want is PlanWant.Run or PlanWant.Urgent && e.Class is EnergySource.Grid && e.Start < before
                && plan.Slots.Single(s => s.Slot.Start == e.Start).Zone == zone)
            .Sum(e => e.EnergyKwh);

    [Fact]
    public void A_morning_trip_to_100_percent_keeps_charging_in_the_cheap_zone_until_the_car_reports_it()
    {
        // Thursday 2026-12-17 as live: floor 90 + 22.55 points + margin 10 clamps the 07:30 school trip to 100 %; the car must be ready at 07:00.
        var now = Local(2026, 12, 17, 5, 45);
        var trip = new Trip("Kurs", Local(2026, 12, 17, 7, 30), 18);
        var ready = Local(2026, 12, 17, 7);

        var behind = PlanAt(now, reported: 97, trip);
        var goal = Assert.Single(behind.Device(Car)!.Goals);
        Assert.NotEqual(GoalStatus.Met, goal.Status);
        Assert.Equal(LastPointsKwh, goal.PlannedKwh, 6);
        Assert.Equal(LastPointsKwh, GridKwh(behind, ready, "offpeak"), 6);
        Assert.Equal(0, GridKwh(behind, ready, "morning_peak"), 9);

        var reported = PlanAt(now, reported: 100, trip);
        Assert.Equal(GoalStatus.Met, Assert.Single(reported.Device(Car)!.Goals).Status);
        Assert.Equal(PlanWant.Done, reported.Device(Car)!.Entries[0].Want);
    }

    [Fact]
    public void The_weekly_full_charge_places_the_last_points_by_midnight_until_the_car_reports_100_percent()
    {
        // Saturday 2026-12-19, 21:00: the weekly full charge is due at midnight, off-peak from 21:00.
        var now = Local(2026, 12, 19, 21);
        var midnight = Local(2026, 12, 20, 0);

        var behind = PlanAt(now, reported: 97);
        var goal = Assert.Single(behind.Device(Car)!.Goals);
        Assert.NotEqual(GoalStatus.Met, goal.Status);
        Assert.Equal(LastPointsKwh, GridKwh(behind, midnight, "offpeak"), 6);

        var reported = PlanAt(now, reported: 100);
        Assert.Equal(PlanWant.Done, reported.Device(Car)!.Entries[0].Want);
    }
}
