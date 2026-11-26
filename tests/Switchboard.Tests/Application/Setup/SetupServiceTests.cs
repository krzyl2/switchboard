using System.Collections.Immutable;
using Microsoft.Extensions.Logging.Abstractions;
using Switchboard.Application.Configuration;
using Switchboard.Application.Options;
using Switchboard.Application.Setup;
using Switchboard.Application.Setup.Discovery;
using Switchboard.Application.Setup.SelfTest;
using Switchboard.Application.Signals;
using Switchboard.Domain.Signals;
using Switchboard.Infrastructure.Configuration;
using Switchboard.Tests.Infrastructure;
using Switchboard.Tests.Support;
using MsOptions = Microsoft.Extensions.Options.Options;

namespace Switchboard.Tests.Application.Setup;

/// <summary>
/// UI-05, UI-06 and SAFE-06 end to end in the backend: a draft is validated exactly as it would be
/// written (runtime parser and wizard rules), refused with the exact field when it is wrong (the file
/// untouched), saved atomically with a backup only after the not-a-protective-device statement was
/// acknowledged, and hot-loaded by the running watcher without a restart. Re-running the wizard on a
/// file keeps every device.
/// </summary>
public sealed class SetupServiceTests : IDisposable
{
    private static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(500);
    private readonly TempDataDirectory _root = new();
    private readonly ObservableTimeProvider _time = new();
    private readonly SignalInbox _inbox = new();
    private readonly ConfigurationFileReader _reader;
    private readonly ConfigurationFileWatcher _watcher;
    private readonly SetupService _service;

    public SetupServiceTests()
    {
        Directory.CreateDirectory(ConfigDirectory);
        _reader = new ConfigurationFileReader(FilePath, 262144, TestConfigurations.Defaults);
        _watcher = new ConfigurationFileWatcher(
            _reader,
            _inbox,
            MsOptions.Create(new ConfigurationOptions { ReloadDebounce = Debounce, PollInterval = TimeSpan.FromSeconds(5), MaxFileBytes = 262144 }),
            _time,
            NullLogger<ConfigurationFileWatcher>.Instance) { FileEventsEnabled = false };
        _service = new SetupService(
            new ConfigurationDocumentStore(_reader, 10, _time, NullLogger<ConfigurationDocumentStore>.Instance),
            new SetupDocumentCodec(_reader, TestConfigurations.Defaults),
            _watcher,
            new EntityDiscoveryCache(new FixtureDiscovery(), _time, TimeSpan.FromMinutes(1)),
            new FakeReadouts(_time),
            new PhaseEvidenceStore(20),
            new NoRuntime(),
            SetupFixtures.Defaults,
            SetupFixtures.Control,
            new SignalClock(_time),
            _time,
            MsOptions.Create(DiscoveryLinkTests.Options()),
            NullLogger<SetupService>.Instance);
    }

    private string ConfigDirectory => Path.Combine(_root.Path, "config");

    private string FilePath => Path.Combine(ConfigDirectory, "switchboard.yaml");

    public void Dispose()
    {
        _watcher.Dispose();
        _root.Dispose();
    }

    [Fact]
    public async Task Clean_install_is_saved_without_backup_and_hot_loaded()
    {
        _watcher.Start();
        Assert.Equal("missing", _service.LoadDraft().FileState);

        var saved = Assert.IsType<SaveResult.Saved>(await SaveAsync(SetupFixtures.MaintainerDraft(), null));

        Assert.Null(saved.Backup);
        Assert.Equal((true, ConfigurationStatus.Valid), (saved.Reloaded, saved.LoadedStatus));
        Assert.Equal(ConfigurationStatus.Valid, TestConfigurations.Parse(File.ReadAllText(FilePath)).Status);
    }

    [Fact]
    public async Task Saved_document_hot_reloaded_without_restart()
    {
        // The running watcher (the same one the add-on uses) reads the new file and hands the store
        // the new configuration: 20 signals (the charger's stop included) and the four devices, no restart.
        File.WriteAllText(FilePath, TestConfigurations.Example);
        _watcher.Start();
        Assert.True(_inbox.Reader.TryRead(out _));
        var draft = _service.LoadDraft();
        var renamed = draft.Draft with
        {
            Devices = [draft.Draft.Devices[0] with { Name = "Grzałka łazienka" }, .. draft.Draft.Devices.Skip(1)],
            Acknowledgements = new AcknowledgementsDraft { NotProtective = true, CommentsDropped = true },
        };

        var saved = Assert.IsType<SaveResult.Saved>(await SaveAsync(renamed, draft.Revision));

        Assert.True(saved.Reloaded);
        Assert.True(_inbox.Reader.TryRead(out var message));
        var result = Assert.IsType<ConfigurationInput>(message).Result;
        Assert.Equal((ConfigurationStatus.Valid, 22), (result.Status, result.Configuration!.Signals.Length));
        Assert.Equal(["Grzałka łazienka", "Grzałka CWU L2", "Grzałka CWU L3", "Ładowarka go-e"], result.Configuration.Devices.Select(d => d.Name));
        Assert.NotNull(saved.Backup);
        Assert.Equal(TestConfigurations.Example, File.ReadAllText(Path.Combine(ConfigDirectory, saved.Backup!)));
    }

    [Fact]
    public async Task Re_running_the_wizard_on_the_example_keeps_every_device()
    {
        File.WriteAllText(FilePath, TestConfigurations.Example);
        _watcher.Start();
        var draft = _service.LoadDraft();
        Assert.Equal(("valid", true), (draft.FileState, draft.HasComments));
        Assert.Equal(4, draft.Draft.Devices.Count);

        var saved = await SaveAsync(draft.Draft with { Acknowledgements = new AcknowledgementsDraft { NotProtective = true, CommentsDropped = true } }, draft.Revision);

        Assert.IsType<SaveResult.Saved>(saved);
        var before = TestConfigurations.Valid(TestConfigurations.Example).Configuration!;
        var after = TestConfigurations.Valid(File.ReadAllText(FilePath)).Configuration!;
        Assert.Equal(before.Devices.Select(d => (d.Id, d.Name, d.Type, d.Stages[0].Actuator, d.Stages[0].Phases[0])), after.Devices.Select(d => (d.Id, d.Name, d.Type, d.Stages[0].Actuator, d.Stages[0].Phases[0])));
        Assert.Equal(before.Signals.Select(s => s.ToString()), after.Signals.Select(s => s.ToString()));
    }

    [Fact]
    public async Task Invalid_draft_refused_file_untouched()
    {
        File.WriteAllText(FilePath, TestConfigurations.Example);
        var draft = _service.LoadDraft();
        var broken = draft.Draft with
        {
            Devices = [draft.Draft.Devices[0] with { RatedCurrentA = 99 }, .. draft.Draft.Devices.Skip(1)],
            Acknowledgements = new AcknowledgementsDraft { NotProtective = true, CommentsDropped = true },
        };

        var refused = Assert.IsType<SaveResult.Refused>(await _service.SaveAsync(broken, draft.Revision, CancellationToken.None));

        Assert.Contains(refused.Issues, i => i.Field == "devices[0].ratedCurrentA" && i.Severity == IssueSeverity.Error);
        Assert.Equal(TestConfigurations.Example, File.ReadAllText(FilePath));
        Assert.Single(Directory.GetFiles(ConfigDirectory));
    }

    [Fact]
    public async Task Save_without_not_protective_acknowledgement_is_refused()
    {
        var refused = Assert.IsType<SaveResult.Refused>(await _service.SaveAsync(SetupFixtures.MaintainerDraft(acknowledged: false), null, CancellationToken.None));

        Assert.Contains(refused.Issues, i => i.Code == SetupIssueCodes.AcknowledgementRequired && i.Field == "acknowledgements.notProtective");
        Assert.False(File.Exists(FilePath));
    }

    [Fact]
    public async Task Commented_file_requires_comments_acknowledgement()
    {
        File.WriteAllText(FilePath, TestConfigurations.Example);
        _watcher.Start();
        var draft = _service.LoadDraft();

        var refused = Assert.IsType<SaveResult.Refused>(await _service.SaveAsync(draft.Draft with { Acknowledgements = new AcknowledgementsDraft { NotProtective = true } }, draft.Revision, CancellationToken.None));
        Assert.Contains(refused.Issues, i => i.Code == SetupIssueCodes.CommentsAcknowledgementRequired && i.Field == "acknowledgements.commentsDropped");

        Assert.IsType<SaveResult.Saved>(await SaveAsync(draft.Draft with { Acknowledgements = new AcknowledgementsDraft { NotProtective = true, CommentsDropped = true } }, draft.Revision));

        // The wizard's own header is no comment of the user's: the next save does not ask again.
        var again = _service.LoadDraft();
        Assert.False(again.HasComments);
        Assert.IsType<SaveResult.Saved>(await SaveAsync(again.Draft with { Acknowledgements = new AcknowledgementsDraft { NotProtective = true } }, again.Revision));
    }

    [Fact]
    public async Task Stale_base_revision_is_409_and_writes_nothing()
    {
        File.WriteAllText(FilePath, TestConfigurations.Example);
        var draft = _service.LoadDraft();
        File.AppendAllText(FilePath, "# a hand edit meanwhile\n");

        var conflict = Assert.IsType<SaveResult.Conflict>(await _service.SaveAsync(draft.Draft with { Acknowledgements = new AcknowledgementsDraft { NotProtective = true, CommentsDropped = true } }, draft.Revision, CancellationToken.None));

        Assert.NotEqual(draft.Revision, conflict.CurrentRevision);
        Assert.EndsWith("# a hand edit meanwhile\n", File.ReadAllText(FilePath), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Unreadable_file_is_not_overwritten_without_acknowledgement()
    {
        // A YAML syntax error leaves the wizard an empty draft: saving it would replace the whole file.
        File.WriteAllText(FilePath, "schema_version: 1\ndevices: [unclosed\n");
        _watcher.Start();
        var draft = _service.LoadDraft();
        Assert.True(draft.Unreadable);
        Assert.Contains(draft.FileIssues, i => i.Args["issue"] == ConfigurationIssueCodes.YamlSyntax);

        var refused = Assert.IsType<SaveResult.Refused>(await _service.SaveAsync(SetupFixtures.MaintainerDraft(), draft.Revision, CancellationToken.None));
        Assert.Contains(refused.Issues, i => i.Code == SetupIssueCodes.ReplaceUnreadableRequired && i.Field == "acknowledgements.replaceUnreadable");

        var replace = SetupFixtures.MaintainerDraft() with { Acknowledgements = new AcknowledgementsDraft { NotProtective = true, ReplaceUnreadable = true } };
        var saved = Assert.IsType<SaveResult.Saved>(await SaveAsync(replace, draft.Revision));
        Assert.Equal("schema_version: 1\ndevices: [unclosed\n", File.ReadAllText(Path.Combine(ConfigDirectory, saved.Backup!)));
    }

    [Fact]
    public async Task Validation_reports_the_parser_and_the_wizard_rules_together()
    {
        var draft = SetupFixtures.MaintainerDraft();
        var outcome = await _service.ValidateAsync(draft with { Connection = draft.Connection with { BreakerRatingA = null } }, CancellationToken.None);

        Assert.False(outcome.Valid);
        Assert.Single(outcome.Issues, i => i.Field == "connection.breakerRatingA" && i.Severity == IssueSeverity.Error);
        Assert.Contains(outcome.Issues, i => i.Code == SetupIssueCodes.PhaseSelfTestMissing);
    }

    // The expert editor (api/setup/file): the whole file as text, saved byte for byte, so comments and the sections the wizard
    // drops (ev:, control.ev) survive. A one-line change of the trip calendar is the case it was built for.
    private const string EvCharger =
        "  - id: ev_charger\n    type: modulating\n    actuator: number.charger_current\n    phase: L1\n    min: 6\n    max: 16\n    step: 1\n    value_per_kwh: 2.03\n    sources: pv_and_zone:offpeak\n";

    private static string EvDocument(string calendar) =>
        "# Kalendarz kursów z Google\n" + TestDevices.Document(
            EvCharger,
            control: "  ev:\n    floor: 50\n",
            extra: $"planner:\n  dispatch: narrow\n\nev:\n  device: ev_charger\n  capacity_kwh: 18\n  soc: {{ entity: sensor.car_battery_level }}\n  calendar: {{ entity: {calendar} }}  # kursy\n");

    [Fact]
    public async Task Text_save_writes_the_text_byte_for_byte_backs_up_the_original_and_is_hot_loaded()
    {
        // Why: the editor exists so a hand edit keeps everything the wizard cannot (comments, ev:, control.ev). Any rewrite of the text
        // on the way to disk (mapper, writer, newline or whitespace changes) would break that.
        var original = EvDocument("calendar.kursy");
        Assert.Equal(ConfigurationStatus.Valid, TestConfigurations.Parse(original).Status);
        File.WriteAllText(FilePath, original);
        _watcher.Start();
        Assert.True(_inbox.Reader.TryRead(out _));
        var file = _service.LoadFile();
        Assert.Equal((true, original), (file.Exists, file.Text));
        Assert.DoesNotContain(file.Issues, i => i.Severity == IssueSeverity.Error);
        var edited = EvDocument("calendar.trips");

        var saved = Assert.IsType<SaveResult.Saved>(await SaveTextAsync(edited, file.Revision));

        Assert.Equal((true, ConfigurationStatus.Valid), (saved.Reloaded, saved.LoadedStatus));
        Assert.Equal(edited, File.ReadAllText(FilePath));
        Assert.Equal(original, File.ReadAllText(Path.Combine(ConfigDirectory, saved.Backup!)));
        Assert.True(_inbox.Reader.TryRead(out var message));
        var configuration = Assert.IsType<ConfigurationInput>(message).Result.Configuration!;
        Assert.Equal("calendar.trips", configuration.Signals.Single(s => s.Role == SignalRole.EvCalendar).Entity.Value);
    }

    [Fact]
    public async Task Text_with_a_parser_error_is_refused_at_its_line_and_the_file_is_untouched()
    {
        var original = EvDocument("calendar.kursy");
        File.WriteAllText(FilePath, original);
        var revision = _service.LoadFile().Revision;
        var broken = original.Replace("floor: 50", "floor: 120", StringComparison.Ordinal);

        var refused = Assert.IsType<SaveResult.Refused>(await _service.SaveTextAsync(broken, revision, CancellationToken.None));

        var issue = Assert.Single(refused.Issues, i => i.DocumentPath == "control.ev.floor");
        Assert.Equal(IssueSeverity.Error, issue.Severity);
        var line = Array.FindIndex(broken.Split('\n'), l => l.Contains("floor: 120", StringComparison.Ordinal)) + 1;
        Assert.Equal(line.ToString(System.Globalization.CultureInfo.InvariantCulture), issue.Args["line"]);
        Assert.Equal(original, File.ReadAllText(FilePath));
        var checkedOnly = Assert.Single(_service.CheckText(broken).Issues, i => i.DocumentPath == "control.ev.floor");
        Assert.Equal((issue.Message, issue.Args["line"]), (checkedOnly.Message, checkedOnly.Args["line"]));
    }

    [Fact]
    public async Task Text_save_from_a_stale_revision_is_a_conflict_and_writes_nothing()
    {
        var original = EvDocument("calendar.kursy");
        File.WriteAllText(FilePath, original);
        var stale = _service.LoadFile().Revision;
        var changedMeanwhile = original + "\n";
        File.WriteAllText(FilePath, changedMeanwhile);

        var conflict = Assert.IsType<SaveResult.Conflict>(await _service.SaveTextAsync(EvDocument("calendar.trips"), stale, CancellationToken.None));

        Assert.Equal(_service.LoadFile().Revision, conflict.CurrentRevision);
        Assert.Equal(changedMeanwhile, File.ReadAllText(FilePath));
    }

    [Fact]
    public async Task Unchanged_text_writes_no_backup()
    {
        var original = EvDocument("calendar.kursy");
        File.WriteAllText(FilePath, original);
        var revision = _service.LoadFile().Revision;

        var saved = Assert.IsType<SaveResult.Saved>(await _service.SaveTextAsync(original, revision, CancellationToken.None));

        Assert.Equal((revision, (string?)null), (saved.Revision, saved.Backup));
        Assert.Equal(["switchboard.yaml"], Directory.GetFiles(ConfigDirectory).Select(Path.GetFileName));
    }

    [Fact]
    public async Task Text_editor_never_creates_the_first_file()
    {
        // Why: SAFE-06. The first file comes from the wizard, which carries the not-a-protective-device acknowledgement.
        var refused = Assert.IsType<SaveResult.Refused>(await _service.SaveTextAsync(EvDocument("calendar.kursy"), null, CancellationToken.None));

        Assert.Equal(SetupIssueCodes.DocumentInvalid, Assert.Single(refused.Issues).Code);
        Assert.False(File.Exists(FilePath));
        Assert.Equal((false, (string?)null), (_service.LoadFile().Exists, _service.LoadFile().Text));
    }

    private async Task<SaveResult> SaveTextAsync(string text, string? revision)
    {
        var save = _service.SaveTextAsync(text, revision, CancellationToken.None);
        if (!save.IsCompleted)
        {
            await _time.WaitForTimerAsync(Debounce);
            _time.Advance(Debounce);
        }

        return await save.Soon();
    }

    private async Task<SaveResult> SaveAsync(SetupDraft draft, string? revision)
    {
        var save = _service.SaveAsync(draft, revision, CancellationToken.None);
        if (!save.IsCompleted)
        {
            await _time.WaitForTimerAsync(Debounce);
            _time.Advance(Debounce);
        }

        return await save.Soon();
    }

    private sealed class FixtureDiscovery : IEntityDiscoverySource
    {
        public Task<DiscoverySnapshot> ReadAsync(CancellationToken cancellationToken) => Task.FromResult(SetupValidatorTests.Fixture());
    }

    private sealed class NoRuntime : ISetupRuntimeView
    {
        public SwitchboardConfiguration? Configuration => null;

        public IReadOnlyDictionary<EntityId, TimeSpan> DetectedRefresh { get; } = ImmutableDictionary<EntityId, TimeSpan>.Empty;
    }
}
