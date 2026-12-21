using Azure.Data.Tables;
using Microsoft.Extensions.Logging;
using Tempo.Certificates.Application;
using Tempo.Certificates.Domain;

namespace Tempo.Certificates.Infrastructure.Tests;

public sealed class TableDeviceStoreTests(Azurite azurite)
{
    private const long Now = 1800000000;
    private const string Id = "0123456789abcdef0123456789abcdef";

    private readonly RecordingLogger logger = new();
    private TableClient state = null!;
    private TableClient registry = null!;

    [Fact]
    [Trait("python", "test_adapters.py::test_registry_is_separate_and_never_writable_by_device_requests")]
    public async Task Accept_writes_the_nonce_and_state_row_together_and_never_the_registry()
    {
        var store = await Store();
        var row = (await store.GetAsync(Id, DeviceLane.Device, Token))!;
        Assert.Null(row.ETag);
        Assert.Equal(("idle", "public", "name", true), (row.State, row.PublicKey, row.Hostname, row.Enabled));

        Assert.True(await store.AcceptAsync(row, new string('a', 64), Now + 600, Token));

        var nonce = (await state.GetEntityAsync<TableEntity>(Id, "nonce-" + new string('a', 64), cancellationToken: Token)).Value;
        Assert.Equal((int)(Now + 600), nonce["expires"]);
        var written = (await state.GetEntityAsync<TableEntity>(Id, DeviceLane.Device, cancellationToken: Token)).Value;
        Assert.DoesNotContain(written.Keys, key => key is "public_key" or "hostname" or "enabled" or "product");
        Assert.Equal(["identity"], await Keys(registry));
    }

    [Fact]
    public async Task An_unregistered_device_has_no_row()
    {
        var store = await Store();

        Assert.Null(await store.GetAsync("f" + Id[1..], DeviceLane.Device, Token));
    }

    [Fact]
    [Trait("python", "test_adapters.py::test_failed_state_etag_does_not_consume_nonce_in_batch_contract")]
    [Trait("python", "test_adapters.py::test_conflict_and_replay_have_distinct_atomic_outcomes")]
    public async Task A_stale_etag_consumes_no_nonce_and_a_used_nonce_is_a_replay()
    {
        var store = await Store();
        var row = (await store.GetAsync(Id, DeviceLane.Device, Token))!;
        Assert.True(await store.AcceptAsync(row, "first", Now + 600, Token));

        Assert.False(await store.AcceptAsync(row, "retry", Now + 600, Token));
        Assert.DoesNotContain("nonce-retry", await Keys(state));

        var current = (await store.GetAsync(Id, DeviceLane.Device, Token))!;
        Assert.True(await store.AcceptAsync(current, "retry", Now + 600, Token));
        var replay = await Assert.ThrowsAsync<RejectedRequestException>(
            async () => await store.AcceptAsync((await store.GetAsync(Id, DeviceLane.Device, Token))!, "retry", Now + 600, Token));
        Assert.Equal(("replayed_request", 409), (replay.Code, replay.Status));
    }

    [Fact]
    public async Task Replace_succeeds_only_on_the_current_etag()
    {
        var store = await Store();
        var row = (await store.GetAsync(Id, DeviceLane.Device, Token))!;
        Assert.True(await store.ReplaceAsync(row, Token));
        Assert.False(await store.ReplaceAsync(row, Token));

        var current = (await store.GetAsync(Id, DeviceLane.Device, Token))!;
        current.State = "pending";
        Assert.True(await store.ReplaceAsync(current, Token));
        await state.DeleteEntityAsync(Id, DeviceLane.Device, cancellationToken: Token);
        Assert.False(await store.ReplaceAsync(current, Token));
    }

    [Fact]
    [Trait("python", "test_adapters.py::test_nonce_cleanup_preserves_live_records_and_expiry_boundary")]
    public async Task The_sweep_keeps_live_nonces_and_the_expiry_boundary()
    {
        var store = await Store();
        foreach (var (name, expires) in new[] { ("old", Now - 1), ("boundary", Now), ("live", Now + 600) })
        {
            await state.AddEntityAsync(new TableEntity(Id, "nonce-" + name) { ["expires"] = (int)expires }, Token);
        }

        Assert.Equal(1, await store.ExpireNoncesAsync(Now, Id, 32, Token));
        Assert.Equal(["nonce-boundary", "nonce-live"], await Keys(state));
    }

    [Fact]
    [Trait("python", "test_adapters.py::test_api_cleanup_is_bounded_scoped_and_independent_of_worker")]
    public async Task The_device_sweep_is_bounded_and_scoped_and_the_worker_sweep_takes_all()
    {
        var store = await Store();
        foreach (var partition in new[] { Id, "other" })
        {
            await state.SubmitTransactionAsync(
                Enumerable.Range(0, 40).Select(index => new TableTransactionAction(
                    TableTransactionActionType.Add, new TableEntity(partition, "nonce-" + index) { ["expires"] = (int)(Now - 1) })),
                Token);
        }

        Assert.Equal(32, await store.ExpireNoncesAsync(Now, Id, 32, Token));
        Assert.Equal([(LogLevel.Warning, "nonce_cleanup_budget_reached limit=32")], logger.Lines);
        Assert.Equal(48, (await Keys(state)).Count);

        Assert.Equal(48, await store.ExpireNoncesAsync(Now, null, 1000, Token));
        Assert.Empty(await Keys(state));
    }

    [Fact]
    public async Task Candidates_are_due_jobs_of_enabled_devices_including_python_written_rows()
    {
        var store = await Store();
        await registry.AddEntityAsync(Registration("b" + Id[1..], enabled: false), Token);
        // Python writes ints as Edm.Int32 when they fit; the filter must still match them.
        await state.AddEntityAsync(new TableEntity(Id, DeviceLane.Dns) { ["state"] = "pending", ["next_attempt"] = (int)Now }, Token);
        await state.AddEntityAsync(new TableEntity(Id, DeviceLane.Device) { ["state"] = "running", ["next_attempt"] = (int)(Now - 1) }, Token);
        await state.AddEntityAsync(new TableEntity("b" + Id[1..], DeviceLane.Device) { ["state"] = "pending", ["next_attempt"] = (int)Now }, Token);
        await state.AddEntityAsync(new TableEntity("c" + Id[1..], DeviceLane.Device) { ["state"] = "pending", ["next_attempt"] = (int)Now }, Token);
        await state.AddEntityAsync(new TableEntity(Id, "nonce-x") { ["state"] = "pending", ["next_attempt"] = (int)Now }, Token);

        var due = await Candidates(store, Now);
        Assert.Equal([DeviceLane.Device, DeviceLane.Dns], due.Select(row => row.Lane).Order());

        Assert.Single(await Candidates(store, Now - 1));
        await state.UpsertEntityAsync(new TableEntity(Id, DeviceLane.Dns) { ["state"] = "ready", ["next_attempt"] = (int)Now }, cancellationToken: Token);
        Assert.Single(await Candidates(store, Now));
    }

    [Fact]
    public async Task A_python_shaped_row_round_trips_with_the_same_properties_and_types()
    {
        var store = await Store();
        var python = new TableEntity(Id, DeviceLane.Device)
        {
            ["state"] = "ready", ["operation"] = "certificate", ["attempts"] = 1, ["next_attempt"] = (int)Now,
            ["job_id"] = "job", ["error"] = "", ["retry_after"] = (int)(Now + 60), ["csr"] = "", ["certificate"] = "chain",
            ["renew_after"] = (int)(Now + 10), ["expires_at"] = (int)(Now + 20), ["request_window"] = (int)Now,
            ["request_count"] = 2, ["last_request"] = (int)Now, ["lease"] = "", ["challenge"] = "",
            ["completed_job"] = "job", ["issue_window"] = (int)Now, ["issue_count"] = 1, ["address"] = "", ["desired_address"] = "",
        };
        await state.AddEntityAsync(python, Token);

        Assert.True(await store.ReplaceAsync((await store.GetAsync(Id, DeviceLane.Device, Token))!, Token));

        var written = (await state.GetEntityAsync<TableEntity>(Id, DeviceLane.Device, cancellationToken: Token)).Value;
        Assert.Equal(Shape(python), Shape(written));
    }

    [Fact]
    public async Task Addresses_an_unfinished_job_may_have_published_are_stored()
    {
        var store = await Store();
        var row = (await store.GetAsync(Id, DeviceLane.Dns, Token))!;
        row.PublishedAddresses = "192.168.1.33 192.168.1.34";
        Assert.True(await store.ReplaceAsync(row, Token));

        var written = (await state.GetEntityAsync<TableEntity>(Id, DeviceLane.Dns, cancellationToken: Token)).Value;
        Assert.Equal("192.168.1.33 192.168.1.34", written["published_addresses"]);
        Assert.Equal("192.168.1.33 192.168.1.34", (await store.GetAsync(Id, DeviceLane.Dns, Token))!.PublishedAddresses);
    }

    [Fact]
    public async Task Times_beyond_int32_are_written_as_int64_and_read_back()
    {
        var store = await Store();
        var row = (await store.GetAsync(Id, DeviceLane.Device, Token))!;
        row.RenewAfter = int.MaxValue + 1L;
        Assert.True(await store.ReplaceAsync(row, Token));

        var written = (await state.GetEntityAsync<TableEntity>(Id, DeviceLane.Device, cancellationToken: Token)).Value;
        Assert.IsType<long>(written["renew_after"]);
        Assert.Equal(int.MaxValue + 1L, (await store.GetAsync(Id, DeviceLane.Device, Token))!.RenewAfter);
    }

    [Fact]
    public async Task The_fleet_issuance_row_is_written_under_its_etag()
    {
        var store = await Store();
        var empty = await store.GetFleetIssuanceAsync(Token);
        Assert.Equal(new FleetIssuance("", null), empty);

        Assert.True(await store.ReplaceFleetIssuanceAsync(empty with { History = "1" }, Token));
        Assert.False(await store.ReplaceFleetIssuanceAsync(empty with { History = "2" }, Token));
        var current = await store.GetFleetIssuanceAsync(Token);
        Assert.Equal("1", current.History);
        Assert.True(await store.ReplaceFleetIssuanceAsync(current with { History = "1 2" }, Token));
        Assert.False(await store.ReplaceFleetIssuanceAsync(current with { History = "x" }, Token));
        Assert.Equal("1 2", (await store.GetFleetIssuanceAsync(Token)).History);
    }

    [Fact]
    public async Task The_expiry_check_row_is_written_under_its_etag()
    {
        var store = await Store();
        var never = await store.GetExpiryCheckAsync(Token);
        Assert.Equal(new ExpiryCheck(0, null), never);

        Assert.True(await store.ReplaceExpiryCheckAsync(never with { LastCompleted = Now }, Token));
        Assert.False(await store.ReplaceExpiryCheckAsync(never with { LastCompleted = Now + 1 }, Token));
        Assert.Equal(Now, (await store.GetExpiryCheckAsync(Token)).LastCompleted);
    }

    [Fact]
    public async Task Only_enabled_devices_certificates_expiring_in_time_are_counted()
    {
        var store = await Store();
        await registry.AddEntityAsync(Registration("b" + Id[1..], enabled: false), Token);
        await registry.AddEntityAsync(Registration("c" + Id[1..]), Token);
        await state.AddEntityAsync(new TableEntity(Id, DeviceLane.Device) { ["expires_at"] = (int)(Now + 10) }, Token);
        await state.AddEntityAsync(new TableEntity("b" + Id[1..], DeviceLane.Device) { ["expires_at"] = (int)(Now + 10) }, Token);
        await state.AddEntityAsync(new TableEntity("c" + Id[1..], DeviceLane.Device) { ["expires_at"] = (int)(Now + 100) }, Token);
        await state.AddEntityAsync(new TableEntity(Id, DeviceLane.Dns) { ["expires_at"] = (int)(Now + 10) }, Token);

        Assert.Equal(1, await store.CountCertificatesExpiringBeforeAsync(Now + 50, Token));
        Assert.Equal(2, await store.CountCertificatesExpiringBeforeAsync(Now + 101, Token));
    }

    [Fact]
    public async Task A_registry_entry_without_its_identity_fields_is_a_service_fault()
    {
        var store = await Store();
        await registry.UpsertEntityAsync(new TableEntity(Id, "identity") { ["hostname"] = "name" }, TableUpdateMode.Replace, Token);

        await Assert.ThrowsAsync<InvalidDataException>(() => store.GetAsync(Id, DeviceLane.Device, Token));
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private async Task<TableDeviceStore> Store()
    {
        state = await azurite.TableAsync();
        registry = await azurite.TableAsync();
        await registry.AddEntityAsync(Registration(Id), Token);
        return new TableDeviceStore(state, registry, logger);
    }

    private static TableEntity Registration(string identifier, bool enabled = true) =>
        new(identifier, "identity") { ["public_key"] = "public", ["hostname"] = "name", ["enabled"] = enabled, ["product"] = "tempo" };

    private static async Task<List<DeviceRow>> Candidates(TableDeviceStore store, long now)
    {
        var rows = new List<DeviceRow>();
        await foreach (var row in store.CandidatesAsync(now, Token))
        {
            rows.Add(row);
        }

        return rows;
    }

    private static async Task<List<string>> Keys(TableClient table)
    {
        var keys = new List<string>();
        await foreach (var entity in table.QueryAsync<TableEntity>(cancellationToken: Token))
        {
            keys.Add(entity.RowKey);
        }

        return [.. keys.Order(StringComparer.Ordinal)];
    }

    private static List<string> Shape(TableEntity entity) =>
        [.. entity.Where(property => property.Key is not ("odata.etag" or "Timestamp"))
            .Select(property => property.Key + ":" + property.Value?.GetType().Name + "=" + property.Value)
            .Order(StringComparer.Ordinal)];

    private sealed class RecordingLogger : ILogger
    {
        public List<(LogLevel Level, string Message)> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add((logLevel, formatter(state, exception)));
    }
}
