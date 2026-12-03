using CommunityOS.Modules.Platform.Application;
using CommunityOS.Modules.Platform.Infrastructure;
using CommunityOS.Modules.Community.Application.Register;
using CommunityOS.Modules.Community.Application.Electricity;
using CommunityOS.Modules.Community.Infrastructure;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace CommunityOS.IntegrationTests;

public class PostgreSqlConnectivityTests : IAsyncLifetime
{
    [Fact]
    public async Task Electricity_topology_preserves_three_roots_across_revisions_and_replacement()
    {
        var token = TestContext.Current.CancellationToken;
        await using var source = NpgsqlDataSource.Create(_postgres.GetConnectionString());
        foreach (var file in new[] { "001_manual_register.sql", "002_ownership_correction.sql",
                     "009_electricity_readings.sql", "010_electricity_replacement.sql", "011_electricity_register_channels.sql",
                     "012_common_electricity_points.sql", "013_meter_installation_details.sql",
                     "014_electricity_metering_trees.sql" })
        {
            var sql = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, file), token);
            await using var migration = source.CreateCommand(sql);
            await migration.ExecuteNonQueryAsync(token);
        }

        var community = Guid.NewGuid();
        var foreign = Guid.NewGuid();
        var starts = new DateOnly(2026, 1, 1);
        var movedOn = starts.AddDays(1);
        var replacedOn = starts.AddDays(2);
        var register = new ManualRegister(new PostgresRegisterStore(source));
        var store = new PostgresElectricityStore(source);
        ElectricityActor Actor() => new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "Synthetic forest acceptance");
        var stations = new[] { new TopologySubstation(Guid.NewGuid(), "Synthetic TP 1"),
            new TopologySubstation(Guid.NewGuid(), "Synthetic TP 2") };
        var roots = Enumerable.Range(0, 3).Select(index =>
            new CommonElectricityPoint(Guid.NewGuid(), $"Root {index}", "Synthetic root boundary")).ToArray();
        var streets = Enumerable.Range(0, 3).Select(index =>
            new CommonElectricityPoint(Guid.NewGuid(), $"Street {index}", "Synthetic street boundary")).ToArray();
        foreach (var point in roots.Concat(streets))
            Assert.Equal(ElectricitySetupOutcome.Created,
                await store.SetupCommonAsync(community, point, point.Designation, starts, Actor(), token, ManualElectricity.Total));
        for (var index = 0; index < 3; index++)
        {
            await register.CreateAsync(community, null, $"Synthetic owner {index}", $"{index}", $"S-{index}", token);
        }
        var plots = (await store.ListPlotsAsync(community, token)).OrderBy(plot => plot.Number).ToArray();
        Assert.Equal(3, plots.Length);
        var leaves = new List<ElectricityInstallation>();
        foreach (var plot in plots)
        {
            Assert.Equal(ElectricitySetupOutcome.Created,
                await store.SetupAsync(community, plot.Id, $"Plot meter {plot.Number}", starts, Actor(), token));
            leaves.Add(Assert.Single(await store.InstallationsAsync(community, plot.Id, token)));
        }
        var forest = Enumerable.Range(0, 3).SelectMany(index => new[]
        {
            new TopologyPlacement(roots[index].Id, 0, null, stations[index == 2 ? 1 : 0].Id),
            new TopologyPlacement(streets[index].Id, 1, roots[index].Id, null),
            new TopologyPlacement(leaves[index].PointId, 2, streets[index].Id, null)
        }).ToArray();
        void AssertForest(ElectricityTopology topology, DateOnly expectedDate, TopologyPlacement[] expected)
        {
            Assert.Equal(expectedDate, topology.StartsOn);
            Assert.Equal(9, topology.Points.Count);
            foreach (var placement in expected)
            {
                var point = Assert.Single(topology.Points, point => point.Id == placement.PointId);
                Assert.Equal((placement.Depth, placement.ParentPointId, placement.SubstationId),
                    (point.Depth, point.ParentPointId, point.SubstationId));
                if (placement.Depth == 0)
                    Assert.Equal(stations.Single(station => station.Id == placement.SubstationId).Designation,
                        point.SubstationDesignation);
            }
            for (var index = 0; index < 3; index++)
                Assert.Equal(plots[index].Id, topology.Points.Single(point => point.Id == leaves[index].PointId).PlotId);
        }

        Assert.Null(await store.TopologyOnAsync(community, starts.AddDays(-1), token));
        Assert.Equal(TopologyPublicationOutcome.InvalidTree,
            await store.PublishTopologyAsync(foreign, starts, stations, forest, Actor(), token));
        Assert.Null(await store.TopologyOnAsync(foreign, starts, token));
        Assert.Equal(TopologyPublicationOutcome.Published,
            await store.PublishTopologyAsync(community, starts, stations, forest, Actor(), token));
        AssertForest((await store.TopologyOnAsync(community, starts, token))!, starts, forest);

        // Keep the shape valid but swap an individual and common point: the database must reject their roles.
        var invalid = forest.Select(point => point.PointId == streets[0].Id ? point with { PointId = leaves[0].PointId }
            : point.PointId == leaves[0].PointId ? point with { PointId = streets[0].Id, ParentPointId = leaves[0].PointId }
            : point).ToArray();
        Assert.Equal(TopologyPublicationOutcome.InvalidTree,
            await store.PublishTopologyAsync(community, movedOn, stations, invalid, Actor(), token));
        AssertForest((await store.TopologyOnAsync(community, movedOn, token))!, starts, forest);
        var moved = forest.Select(point => point.PointId == streets[0].Id
            ? point with { ParentPointId = roots[2].Id } : point).ToArray();
        Assert.Equal(TopologyPublicationOutcome.Published,
            await store.PublishTopologyAsync(community, movedOn, stations, moved, Actor(), token));
        AssertForest((await store.TopologyOnAsync(community, movedOn, token))!, movedOn, moved);
        AssertForest((await store.TopologyOnAsync(community, starts, token))!, starts, forest);

        var replacement = await store.ReplaceAsync(community,
            new(Guid.NewGuid(), leaves[0].Id, replacedOn, "Synthetic replacement", "Forest acceptance"),
            replacedOn, Actor(), token);
        Assert.Equal(ElectricityReplacementOutcome.Replaced, replacement.Outcome);
        var installations = await store.InstallationsAsync(community, plots[0].Id, token);
        Assert.Equal(2, installations.Count);
        Assert.Equal(replacement.InstallationId, installations[0].Id);
        Assert.All(installations, installation => Assert.Equal(leaves[0].PointId, installation.PointId));
        Assert.Equal(replacedOn, installations[1].EndsBefore);
        AssertForest((await store.TopologyOnAsync(community, replacedOn, token))!, movedOn, moved);
        AssertForest((await store.TopologyOnAsync(community, starts, token))!, starts, forest);
        Assert.Null(await store.TopologyOnAsync(foreign, replacedOn, token));
    }

    [Fact]
    public async Task Billing_posts_an_immutable_period_once_and_rejects_stale_inputs()
    {
        var token = TestContext.Current.CancellationToken;
        await using var source = NpgsqlDataSource.Create(_postgres.GetConnectionString());
        foreach (var file in new[] { "001_manual_register.sql", "002_ownership_correction.sql",
                     "009_electricity_readings.sql", "010_electricity_replacement.sql",
                     "011_electricity_register_channels.sql", "012_common_electricity_points.sql", "013_meter_installation_details.sql",
                     "017_regular_billing.sql", "018_billing_recalculation.sql", "019_one_off_accrual.sql",
                     "020_manual_payment.sql", "021_cash_acceptance.sql", "022_bank_statement.sql", "023_bank_dbf.sql",
                     "024_payment_reallocation.sql", "025_payment_correction.sql", "026_overpayment_recognition.sql",
                     "027_member_fee_advance.sql", "028_member_fee_advance_release.sql",
                     "016_manual_water.sql", "030_water_installation_history.sql", "032_water_tariff.sql", "033_water_accrual.sql" })
        {
            await using var migration = source.CreateCommand(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, file), token));
            await migration.ExecuteNonQueryAsync(token);
        }
        var community = Guid.NewGuid();
        var foreign = Guid.NewGuid();
        var from = new DateOnly(2026, 1, 1);
        var until = from.AddMonths(1);
        var period = new BillingPeriod(from, until, until, until.AddDays(15));
        var register = new ManualRegister(new PostgresRegisterStore(source));
        await register.CreateAsync(community, null, "Synthetic owner", "01", "001", token);
        var plot = Assert.Single(await register.ListAsync(community, token));
        ElectricityActor Actor() => new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "Synthetic billing");
        var electricity = new PostgresElectricityStore(source);
        Assert.Equal(ElectricitySetupOutcome.Created, await electricity.SetupAsync(community, plot.PlotId, "Billing meter",
            from, Actor(), token, details: MeterInstallationDetails.Legacy with { Multiplier = 40m }));
        var installation = Assert.Single(await electricity.InstallationsAsync(community, plot.PlotId, token));
        await electricity.RecognizeAsync(community, installation.Id, from, 100m, until, Actor(), token);
        await electricity.RecognizeAsync(community, installation.Id, until, 103m, until, Actor(), token);
        await using var seed = source.CreateCommand("""
            INSERT INTO community_billing.tariff VALUES (@community, gen_random_uuid(), '2026-01-01', NULL, 'Test tariff', '{"total":4}');
            INSERT INTO community_billing.member_fee VALUES (@community, gen_random_uuid(), '2026-01-01', NULL, 'Test fee', 25);
            """);
        seed.Parameters.AddWithValue("community", community);
        await seed.ExecuteNonQueryAsync(token);
        var billing = new PostgresBillingStore(source);
        var first = await billing.PreviewAsync(community, period, token);
        Assert.Equal(480m, Assert.Single(first.Plan.Lines).Electricity!.AmountUah);
        Assert.Null(await billing.HistoryAsync(community, period, token));
        Assert.Empty((await billing.PreviewAsync(foreign, period, token)).Plan.Lines);
        var waterStore = new PostgresWaterStore(source);
        Assert.Equal(ElectricitySetupOutcome.Created, await waterStore.SetupAsync(community,
            new(Guid.NewGuid(), plot.PlotId, "", null, "Billing water meter", from), Actor(), token));
        var waterInstallation = Assert.Single(await waterStore.ListAsync(community, token)).InstallationId;
        await waterStore.RecognizeAsync(community, waterInstallation, from, 10m, until, Actor(), token);
        await waterStore.RecognizeAsync(community, waterInstallation, until, 12.5m, until, Actor(), token);
        await using var waterTariff = source.CreateCommand("""
            INSERT INTO community_billing.water_tariff VALUES (@community, gen_random_uuid(), '2026-01-01', NULL, 'Test water tariff', 20);
            """);
        waterTariff.Parameters.AddWithValue("community", community);
        await waterTariff.ExecuteNonQueryAsync(token);
        var withWater = await billing.PreviewAsync(community, period, token, includeWater: true);
        Assert.Equal(50m, Assert.Single(withWater.Plan.Lines).Water!.AmountUah);
        Assert.NotEqual(first.Digest, withWater.Digest);
        var nextWaterPeriod = new BillingPeriod(until, until.AddDays(1), until.AddDays(1), until.AddDays(15));
        await electricity.RecognizeAsync(community, installation.Id, nextWaterPeriod.Until, 104m, nextWaterPeriod.Until, Actor(), token);
        await waterStore.RecognizeAsync(community, waterInstallation, nextWaterPeriod.Until, 15m, nextWaterPeriod.Until, Actor(), token);
        await using var change = source.CreateCommand("""UPDATE community_billing.tariff SET rates = '{"total":5}';""");
        await change.ExecuteNonQueryAsync(token);
        Assert.Equal("StalePreview", (await billing.PostAsync(community, period, first.Digest, Actor(), token)).Outcome);
        Assert.Null(await billing.HistoryAsync(community, period, token));
        var current = await billing.PreviewAsync(community, period, token);
        await using var forceFailure = source.CreateCommand("""
            ALTER TABLE community_billing.obligation ADD CONSTRAINT force_rollback CHECK (false) NOT VALID;
            """);
        await forceFailure.ExecuteNonQueryAsync(token);
        var rollback = await Assert.ThrowsAsync<PostgresException>(() => billing.PostAsync(community, period, current.Digest, Actor(), token));
        Assert.Equal(PostgresErrorCodes.CheckViolation, rollback.SqlState);
        Assert.Null(await billing.HistoryAsync(community, period, token));
        await using var afterRollback = source.CreateCommand("""
            ALTER TABLE community_billing.obligation DROP CONSTRAINT force_rollback;
            SELECT count(*) FROM community_billing.accrual;
            """);
        Assert.Equal(0L, await afterRollback.ExecuteScalarAsync(token));
        var concurrent = await Task.WhenAll(billing.PostAsync(community, period, current.Digest, Actor(), token),
            billing.PostAsync(community, period, current.Digest, Actor(), token));
        Assert.Contains(concurrent, result => result.Outcome == "Posted");
        Assert.Contains(concurrent, result => result.Outcome == "Replayed");
        Assert.Equal(concurrent[0].Result!.Id, concurrent[1].Result!.Id);
        await using var rows = source.CreateCommand("""
            SELECT count(*) FROM community_billing.accrual a JOIN community_billing.obligation o
            ON o.community_id=a.community_id AND o.accrual_id=a.id;
            """);
        Assert.Equal(2L, await rows.ExecuteScalarAsync(token));
        await using var later = source.CreateCommand("""UPDATE community_billing.tariff SET rates = '{"total":6}';""");
        await later.ExecuteNonQueryAsync(token);
        var historical = await billing.HistoryAsync(community, period, token);
        Assert.Equal(current.Digest, historical!.Digest);
        Assert.Equal(600m, historical.Snapshot.GetProperty("lines")[0].GetProperty("electricity").GetProperty("amountUah").GetDecimal());
        Assert.Null(await billing.HistoryAsync(foreign, period, token));
        var accrual = Assert.Single(await billing.AccrualsAsync(community, historical.Id, token));
        Assert.Empty(await billing.AccrualsAsync(foreign, historical.Id, token));
        var proposal = await billing.PreviewRecalculationAsync(community, accrual.Id, "Synthetic increase", token);
        Assert.Equal(120m, proposal.Plan!.Difference);
        await using var rejectChange = source.CreateCommand("""
            ALTER TABLE community_billing.recalculation ADD CONSTRAINT reject_change CHECK (false);
            """);
        await rejectChange.ExecuteNonQueryAsync(token);
        await Assert.ThrowsAsync<PostgresException>(() => billing.ConfirmRecalculationAsync(community, accrual.Id,
            "Synthetic increase", proposal.Digest!, Actor(), token));
        var afterFailure = Assert.Single(await billing.AccrualsAsync(community, historical.Id, token));
        Assert.Empty(afterFailure.Changes);
        Assert.Equal(600m, afterFailure.EffectiveAmount);
        await using var permitChange = source.CreateCommand("""
            ALTER TABLE community_billing.recalculation DROP CONSTRAINT reject_change;
            """);
        await permitChange.ExecuteNonQueryAsync(token);
        var attempts = await Task.WhenAll(
            billing.ConfirmRecalculationAsync(community, accrual.Id, "Synthetic increase", proposal.Digest!, Actor(), token),
            billing.ConfirmRecalculationAsync(community, accrual.Id, "Synthetic increase", proposal.Digest!, Actor(), token));
        Assert.Contains(attempts, result => result.Outcome == "Applied");
        Assert.Contains(attempts, result => result.Outcome == "Replayed");
        Assert.Equal(attempts[0].Change!.Id, attempts[1].Change!.Id);
        Assert.Equal("NotFound", (await billing.PreviewRecalculationAsync(foreign, accrual.Id, "Foreign", token)).Outcome);
        var unchanged = await billing.PreviewRecalculationAsync(community, accrual.Id, "Synthetic check", token);
        Assert.Equal("Unchanged", (await billing.ConfirmRecalculationAsync(community, accrual.Id, "Synthetic check",
            unchanged.Digest!, Actor(), token)).Outcome);
        var stale = await billing.PreviewRecalculationAsync(community, accrual.Id, "Synthetic reduction", token);
        await change.ExecuteNonQueryAsync(token);
        Assert.Equal("StalePreview", (await billing.ConfirmRecalculationAsync(community, accrual.Id, "Synthetic reduction",
            stale.Digest!, Actor(), token)).Outcome);
        var decrease = await billing.PreviewRecalculationAsync(community, accrual.Id, "Synthetic reduction", token);
        Assert.Equal(-120m, decrease.Plan!.Difference);
        Assert.Equal("Applied", (await billing.ConfirmRecalculationAsync(community, accrual.Id, "Synthetic reduction",
            decrease.Digest!, Actor(), token)).Outcome);
        var final = Assert.Single(await billing.AccrualsAsync(community, historical.Id, token));
        Assert.Equal(600m, final.EffectiveAmount);
        Assert.Equal(600m, final.OriginalAmount);
        Assert.Equal(3, final.Changes.Count);
        await register.CreateAsync(community, null, "Second owner", "02", "002", token);
        var targets = await billing.OneOffAccountsAsync(community, token);
        Assert.Equal(2, targets.Count);
        var batch = new OneOffInput(Guid.NewGuid(), targets.Select(target => target.Id).ToArray(),
            250m, "Synthetic fund", "Test decision", until);
        Assert.False((await billing.PreviewOneOffAsync(foreign, batch, token)).Ready);
        var previewBatch = await billing.PreviewOneOffAsync(community, batch, token);
        Assert.Equal(500m, previewBatch.Total);
        Assert.Empty(await billing.OneOffHistoryAsync(community, token));
        await forceFailure.ExecuteNonQueryAsync(token);
        await Assert.ThrowsAsync<PostgresException>(() => billing.PostOneOffAsync(community, batch, previewBatch.Digest, Actor(), token));
        Assert.Empty(await billing.OneOffHistoryAsync(community, token));
        await afterRollback.ExecuteScalarAsync(token);
        var batchAttempts = await Task.WhenAll(billing.PostOneOffAsync(community, batch, previewBatch.Digest, Actor(), token),
            billing.PostOneOffAsync(community, batch, previewBatch.Digest, Actor(), token));
        Assert.Contains(batchAttempts, result => result.Outcome == "Posted");
        Assert.Contains(batchAttempts, result => result.Outcome == "Replayed");
        Assert.Equal("RequestConflict", (await billing.PostOneOffAsync(community, batch with { Amount = 251m },
            previewBatch.Digest, Actor(), token)).Outcome);
        Assert.Single(await billing.OneOffHistoryAsync(community, token));
        Assert.Empty(await billing.OneOffHistoryAsync(foreign, token));
        await using var oneOffRows = source.CreateCommand("""
            SELECT o.amount_uah FROM community_billing.effective_obligation o
            JOIN community_billing.accrual a ON (a.community_id,a.id)=(o.community_id,o.accrual_id)
            WHERE a.kind='one-off';
            """);
        await using var amounts = await oneOffRows.ExecuteReaderAsync(token);
        Assert.True(await amounts.ReadAsync(token));
        Assert.Equal(250m, amounts.GetDecimal(0));
        Assert.True(await amounts.ReadAsync(token));
        Assert.Equal(250m, amounts.GetDecimal(0));
        Assert.False(await amounts.ReadAsync(token));
        await amounts.DisposeAsync();
        var payer = targets[0].DebtorId!.Value;
        var payment = new PaymentInput(Guid.NewGuid(), payer, until, 300m, "Synthetic receipt");
        Assert.Equal("NotFound", (await billing.RecordPaymentAsync(foreign, payment, Actor(), token)).Outcome);
        Assert.Equal("Recorded", (await billing.RecordPaymentAsync(community, payment, Actor(), token)).Outcome);
        Assert.Equal("Replayed", (await billing.RecordPaymentAsync(community, payment, Actor(), token)).Outcome);
        Assert.Equal("RequestConflict", (await billing.RecordPaymentAsync(community, payment with { Amount = 301m }, Actor(), token)).Outcome);
        var cash = payment with { RequestId = Guid.NewGuid(), Reason = "Synthetic cash" };
        Assert.Equal("NotFound", (await billing.AcceptCashAsync(foreign, cash, Actor(), token)).Outcome);
        await using var rejectCash = source.CreateCommand("""
            ALTER TABLE community_billing.cash_acceptance ADD CONSTRAINT reject_cash CHECK (false);
            """);
        await rejectCash.ExecuteNonQueryAsync(token);
        await Assert.ThrowsAsync<PostgresException>(() => billing.AcceptCashAsync(community, cash, Actor(), token));
        Assert.DoesNotContain((await billing.PaymentDeskAsync(community, token)).GetProperty("payments").EnumerateArray(),
            item => item.GetProperty("id").GetGuid() == cash.RequestId);
        await using var allowCash = source.CreateCommand("""
            ALTER TABLE community_billing.cash_acceptance DROP CONSTRAINT reject_cash;
            """);
        await allowCash.ExecuteNonQueryAsync(token);
        var cashAttempts = await Task.WhenAll(billing.AcceptCashAsync(community, cash, Actor(), token),
            billing.AcceptCashAsync(community, cash, Actor(), token));
        Assert.Contains(cashAttempts, result => result.Outcome == "Accepted");
        Assert.Contains(cashAttempts, result => result.Outcome == "Replayed");
        Assert.Equal(cashAttempts[0].Id, cashAttempts[1].Id);
        Assert.Equal("RequestConflict", (await billing.RecordPaymentAsync(community, cash, Actor(), token)).Outcome);
        Assert.Equal("RequestConflict", (await billing.AcceptCashAsync(community, cash with { Amount = 301m }, Actor(), token)).Outcome);
        var desk = await billing.PaymentDeskAsync(community, token);
        foreach (var item in desk.GetProperty("obligations").EnumerateArray())
        {
            var expectedDue = item.GetProperty("kind").GetString() == "one-off" ? until : period.DueOn;
            Assert.Equal(expectedDue.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                item.GetProperty("dueOn").GetString());
        }
        var bank = Guid.NewGuid();
        await using var seedBank = source.CreateCommand("""
            INSERT INTO community_billing.bank_account (community_id,id,name,source,iban)
            VALUES (@community,@bank,'Synthetic bank','fixture',@iban);
            """);
        seedBank.Parameters.AddWithValue("community", community);
        seedBank.Parameters.AddWithValue("bank", bank);
        seedBank.Parameters.AddWithValue("iban", BankStatementDbfTests.Iban);
        await seedBank.ExecuteNonQueryAsync(token);
        BankStatementCsv Statement(string rows) => BankStatementCsv.Parse(System.Text.Encoding.UTF8.GetBytes(
            "external_id,booked_on,direction,amount,currency\n" + rows));
        var csv = Statement("B-1,2026-02-01,incoming,300,UAH\nB-2,2026-02-02,outgoing,2,UAH");
        var bankPlan = await billing.PreviewBankAsync(community, bank, csv, token);
        Assert.Equal("Ready", bankPlan.Outcome);
        Assert.Equal("NotFound", (await billing.PreviewBankAsync(foreign, bank, csv, token)).Outcome);
        Assert.Equal("InvalidRows", (await billing.PreviewBankAsync(community, bank,
            Statement("B-1,2026-02-01,incoming,300,UAH\ninvalid"), token)).Outcome);
        await using var rejectBank = source.CreateCommand("""
            ALTER TABLE community_billing.bank_transaction ADD CHECK (external_id <> 'B-2');
            """);
        await rejectBank.ExecuteNonQueryAsync(token);
        await Assert.ThrowsAsync<PostgresException>(() => billing.ImportBankAsync(community, bank, csv, bankPlan.Digest!, Actor(), token));
        Assert.Equal(0, (await billing.BankDeskAsync(community, token)).GetProperty("transactions").GetArrayLength());
        await using var allowBank = source.CreateCommand("""
            ALTER TABLE community_billing.bank_transaction DROP CONSTRAINT bank_transaction_external_id_check;
            """);
        await allowBank.ExecuteNonQueryAsync(token);
        var imports = await Task.WhenAll(billing.ImportBankAsync(community, bank, csv, bankPlan.Digest!, Actor(), token),
            billing.ImportBankAsync(community, bank, csv, bankPlan.Digest!, Actor(), token));
        Assert.All(imports, result => Assert.Equal("Imported", result.Outcome));
        var bankRows = (await billing.BankDeskAsync(community, token)).GetProperty("transactions");
        Assert.Equal(2, bankRows.GetArrayLength());
        Assert.All(bankRows.EnumerateArray(), item => Assert.Equal(System.Text.Json.JsonValueKind.Null, item.GetProperty("paymentId").ValueKind));
        var conflictBank = await billing.PreviewBankAsync(community, bank, Statement("B-1,2026-02-01,incoming,301,UAH"), token);
        Assert.Equal("Conflict", Assert.Single(conflictBank.Rows).Status);
        var bankId = bankRows.EnumerateArray().Single(item => item.GetProperty("externalId").GetString() == "B-1").GetProperty("id").GetGuid();
        var recognition = new BankRecognition(bankId, payer, "Synthetic match");
        var recognitionAttempts = await Task.WhenAll(billing.RecognizeBankPaymentAsync(community, recognition, Actor(), token),
            billing.RecognizeBankPaymentAsync(community, recognition, Actor(), token));
        Assert.Contains(recognitionAttempts, result => result.Outcome == "Recognized");
        Assert.Contains(recognitionAttempts, result => result.Outcome == "Replayed");
        Assert.Equal("Unavailable", (await billing.RecognizeBankPaymentAsync(foreign, recognition, Actor(), token)).Outcome);
        var dbf = BankStatementDbf.Parse(BankStatementDbfTests.Create());
        var dbfPlan = await billing.PreviewBankAsync(community, bank, dbf, token);
        Assert.Equal("Ready", dbfPlan.Outcome);
        Assert.Equal("Imported", (await billing.ImportBankAsync(community, bank, dbf, dbfPlan.Digest!, Actor(), token)).Outcome);
        Assert.All((await billing.PreviewBankAsync(community, bank, dbf, token)).Rows, row => Assert.Equal("Duplicate", row.Status));
        var wrongAccount = dbf with { Rows = [dbf.Rows[0] with { StatementAccount = "UA000000000000000000000000002" }] };
        Assert.Equal("BankAccountMismatch", Assert.Single((await billing.PreviewBankAsync(community, bank, wrongAccount, token)).Rows).Status);
        var cashRow = desk.GetProperty("payments").EnumerateArray().Single(item => item.GetProperty("id").GetGuid() == cash.RequestId);
        Assert.Equal(300m, cashRow.GetProperty("available").GetDecimal());
        Assert.Equal(cash.RequestId, cashRow.GetProperty("cashAcceptance").GetProperty("paymentId").GetGuid());
        var obligation = desk.GetProperty("obligations").EnumerateArray().First(row =>
            row.GetProperty("payerId").GetGuid() == payer && row.GetProperty("kind").GetString() == "one-off").GetProperty("id").GetGuid();
        var allocation = new AllocationInput(Guid.NewGuid(), payment.RequestId, "Synthetic allocation", [new(obligation, 200m)]);
        var split = await billing.PreviewAllocationAsync(community, allocation, token);
        Assert.Equal(100m, split.After);
        Assert.Equal(50m, Assert.Single(split.Lines!).After);
        Assert.Equal("NotFound", (await billing.PreviewAllocationAsync(foreign, allocation, token)).Outcome);
        var competing = allocation with { RequestId = Guid.NewGuid() };
        var competingPreview = await billing.PreviewAllocationAsync(community, competing, token);
        await using var denyAllocation = source.CreateCommand("""
            ALTER TABLE community_billing.allocation ADD CONSTRAINT deny_allocation CHECK (false);
            """);
        await denyAllocation.ExecuteNonQueryAsync(token);
        await Assert.ThrowsAsync<PostgresException>(() => billing.AllocateAsync(community, allocation, split.Digest!, Actor(), token));
        Assert.Equal(300m, (await billing.PreviewAllocationAsync(community, allocation, token)).Before);
        await using var allowAllocation = source.CreateCommand("""
            ALTER TABLE community_billing.allocation DROP CONSTRAINT deny_allocation;
            """);
        await allowAllocation.ExecuteNonQueryAsync(token);
        var paymentAttempts = await Task.WhenAll(billing.AllocateAsync(community, allocation, split.Digest!, Actor(), token),
            billing.AllocateAsync(community, competing, competingPreview.Digest!, Actor(), token));
        Assert.Contains(paymentAttempts, result => result.Outcome == "Allocated");
        Assert.Contains(paymentAttempts, result => result.Outcome == "StalePreview");
        var winner = paymentAttempts[0].Outcome == "Allocated" ? (allocation, split) : (competing, competingPreview);
        Assert.Equal("Replayed", (await billing.AllocateAsync(community, winner.Item1, winner.Item2.Digest!, Actor(), token)).Outcome);
        Assert.Equal("RequestConflict", (await billing.AllocateAsync(community, winner.Item1 with { Reason = "Changed" },
            winner.Item2.Digest!, Actor(), token)).Outcome);
        Assert.Equal("ObligationExceeded", (await billing.PreviewAllocationAsync(community,
            allocation with { Lines = [new(obligation, 51m)] }, token)).Outcome);
        var electricityObligation = desk.GetProperty("obligations").EnumerateArray().Single(row =>
            row.GetProperty("kind").GetString() == "electricity").GetProperty("id").GetGuid();
        var regularAllocation = allocation with { RequestId = Guid.NewGuid(), Lines = [new(electricityObligation, 25m)] };
        var beforePayment = await billing.PreviewRecalculationAsync(community, accrual.Id, "Before allocation", token);
        var regularPreview = await billing.PreviewAllocationAsync(community, regularAllocation, token);
        Assert.Equal("Allocated", (await billing.AllocateAsync(community, regularAllocation, regularPreview.Digest!, Actor(), token)).Outcome);
        Assert.Equal(25m, (await billing.PreviewRecalculationAsync(community, accrual.Id, "After allocation", token)).Plan!.AppliedAmount);
        Assert.Equal("StalePreview", (await billing.ConfirmRecalculationAsync(community, accrual.Id,
            "Before allocation", beforePayment.Digest!, Actor(), token)).Outcome);
        var transfer = new ReallocationInput(Guid.NewGuid(), payment.RequestId, winner.Item1.RequestId, false,
            obligation, electricityObligation, 20m, "Synthetic correction");
        var transferPlan = await billing.PreviewReallocationAsync(community, transfer, token);
        Assert.Equal("Ready", transferPlan.Outcome);
        Assert.Equal((50m, 70m), (transferPlan.Source!.Before, transferPlan.Source.After));
        Assert.Equal("NotFound", (await billing.PreviewReallocationAsync(foreign, transfer, token)).Outcome);
        Assert.Equal("SourceExceeded", (await billing.PreviewReallocationAsync(community, transfer with { Amount = 201 }, token)).Outcome);
        await using var denyTransfer = source.CreateCommand("ALTER TABLE community_billing.reallocation ADD CONSTRAINT deny_transfer CHECK (false);");
        await denyTransfer.ExecuteNonQueryAsync(token);
        await Assert.ThrowsAsync<PostgresException>(() => billing.ReallocateAsync(community, transfer, transferPlan.Digest!, Actor(), token));
        Assert.Equal(transferPlan, await billing.PreviewReallocationAsync(community, transfer, token));
        await using var allowTransfer = source.CreateCommand("ALTER TABLE community_billing.reallocation DROP CONSTRAINT deny_transfer;");
        await allowTransfer.ExecuteNonQueryAsync(token);
        var rival = transfer with { RequestId = Guid.NewGuid() };
        var rivalPlan = await billing.PreviewReallocationAsync(community, rival, token);
        var transfers = await Task.WhenAll(billing.ReallocateAsync(community, transfer, transferPlan.Digest!, Actor(), token),
            billing.ReallocateAsync(community, rival, rivalPlan.Digest!, Actor(), token));
        Assert.Contains(transfers, result => result.Outcome == "Reallocated");
        Assert.Contains(transfers, result => result.Outcome == "StalePreview");
        var appliedTransfer = transfers[0].Id is not null ? (transfer, transferPlan) : (rival, rivalPlan);
        Assert.Equal("Replayed", (await billing.ReallocateAsync(community, appliedTransfer.Item1, appliedTransfer.Item2.Digest!, Actor(), token)).Outcome);
        var full = transfer with { RequestId = Guid.NewGuid(), SourceBatchId = appliedTransfer.Item1.RequestId, SourceIsTransfer = true,
            SourceObligationId = electricityObligation, TargetObligationId = obligation };
        var fullPlan = await billing.PreviewReallocationAsync(community, full, token);
        Assert.Equal(20m, fullPlan.Available);
        Assert.Equal("Reallocated", (await billing.ReallocateAsync(community, full, fullPlan.Digest!, Actor(), token)).Outcome);
        var currentPayment = (await billing.PaymentDeskAsync(community, token)).GetProperty("payments").EnumerateArray()
            .Single(item => item.GetProperty("id").GetGuid() == payment.RequestId);
        Assert.Equal(75m, currentPayment.GetProperty("available").GetDecimal());
        Assert.Equal(2, currentPayment.GetProperty("reallocations").GetArrayLength());
        var manual = payment with { RequestId = Guid.NewGuid() };
        Assert.Equal("Recorded", (await billing.RecordPaymentAsync(community, manual, Actor(), token)).Outcome);
        var correction = new PaymentCorrectionInput(Guid.NewGuid(), manual.RequestId, 280m, "Synthetic correction");
        var correctionPlan = await billing.PreviewPaymentCorrectionAsync(community, correction, token);
        Assert.Equal((300m, 300m, 280m, -20m, 280m),
            (correctionPlan.Original, correctionPlan.Current, correctionPlan.Corrected, correctionPlan.Difference, correctionPlan.Available));
        Assert.Equal("NotFound", (await billing.PreviewPaymentCorrectionAsync(foreign, correction, token)).Outcome);
        Assert.Equal("UnsupportedChannel", (await billing.PreviewPaymentCorrectionAsync(community, correction with
            { PaymentId = cash.RequestId }, token)).Outcome);
        Assert.Equal("UnsupportedChannel", (await billing.PreviewPaymentCorrectionAsync(community, correction with
            { PaymentId = bankId }, token)).Outcome);
        Assert.Equal("AllocatedPayment", (await billing.PreviewPaymentCorrectionAsync(community, correction with
            { PaymentId = payment.RequestId }, token)).Outcome);
        Assert.Equal("Unchanged", (await billing.PreviewPaymentCorrectionAsync(community, correction with { Amount = 300m }, token)).Outcome);
        await using var denyCorrection = source.CreateCommand("""
            ALTER TABLE community_billing.payment_correction ADD CONSTRAINT deny_correction CHECK (false);
            """);
        await denyCorrection.ExecuteNonQueryAsync(token);
        await Assert.ThrowsAsync<PostgresException>(() => billing.CorrectPaymentAsync(community, correction, correctionPlan.Digest!, Actor(), token));
        Assert.Equal(correctionPlan, await billing.PreviewPaymentCorrectionAsync(community, correction, token));
        await using var allowCorrection = source.CreateCommand("""
            ALTER TABLE community_billing.payment_correction DROP CONSTRAINT deny_correction;
            """);
        await allowCorrection.ExecuteNonQueryAsync(token);
        var competingCorrection = correction with { RequestId = Guid.NewGuid() };
        var competingCorrectionPlan = await billing.PreviewPaymentCorrectionAsync(community, competingCorrection, token);
        var corrections = await Task.WhenAll(billing.CorrectPaymentAsync(community, correction, correctionPlan.Digest!, Actor(), token),
            billing.CorrectPaymentAsync(community, competingCorrection, competingCorrectionPlan.Digest!, Actor(), token));
        Assert.Contains(corrections, result => result.Outcome == "Corrected");
        Assert.Contains(corrections, result => result.Outcome == "StalePreview");
        var fixedPayment = corrections[0].Id is not null ? (correction, correctionPlan) : (competingCorrection, competingCorrectionPlan);
        Assert.Equal("Replayed", (await billing.CorrectPaymentAsync(community, fixedPayment.Item1, fixedPayment.Item2.Digest!, Actor(), token)).Outcome);
        Assert.Equal("RequestConflict", (await billing.CorrectPaymentAsync(community, fixedPayment.Item1 with { Amount = 281m },
            fixedPayment.Item2.Digest!, Actor(), token)).Outcome);
        var newCorrection = correction with { RequestId = Guid.NewGuid(), Amount = 270m };
        var newPlan = await billing.PreviewPaymentCorrectionAsync(community, newCorrection, token);
        var splitManual = allocation with { RequestId = Guid.NewGuid(), PaymentId = manual.RequestId, Lines = [new(obligation, 10m)] };
        var splitManualPlan = await billing.PreviewAllocationAsync(community, splitManual, token);
        Assert.Equal(280m, splitManualPlan.Before);
        var racing = await Task.WhenAll(billing.CorrectPaymentAsync(community, newCorrection, newPlan.Digest!, Actor(), token),
            billing.AllocateAsync(community, splitManual, splitManualPlan.Digest!, Actor(), token));
        Assert.Single(racing, result => result.Id is not null);
        Assert.Contains(racing, result => result.Outcome == "StalePreview");
        var extraPayment = payment with { RequestId = Guid.NewGuid(), Amount = 500m };
        Assert.Equal("Recorded", (await billing.RecordPaymentAsync(community, extraPayment, Actor(), token)).Outcome);
        var extraAllocation = new AllocationInput(Guid.NewGuid(), extraPayment.RequestId, "Synthetic paid accrual",
            [new(electricityObligation, 475m)]);
        var extraPlan = await billing.PreviewAllocationAsync(community, extraAllocation, token);
        Assert.Equal("Allocated", (await billing.AllocateAsync(community, extraAllocation, extraPlan.Digest!, Actor(), token)).Outcome);
        await using var reduceRate = source.CreateCommand("""UPDATE community_billing.tariff SET rates = '{"total":4}';""");
        await reduceRate.ExecuteNonQueryAsync(token);
        var paidPlan = await billing.PreviewRecalculationAsync(community, accrual.Id, "Synthetic decrease after payment", token);
        Assert.Equal((500m, 0m, 20m), (paidPlan.Plan!.AppliedAmount, paidPlan.Plan.ExcessBefore, paidPlan.Plan.ExcessAfter));
        Assert.Equal("Applied", (await billing.ConfirmRecalculationAsync(community, accrual.Id, "Synthetic decrease after payment",
            paidPlan.Digest!, Actor(), token)).Outcome);
        var paidDesk = await billing.PaymentDeskAsync(community, token);
        var reconciliation = await billing.ReconcilePeriodAsync(community, historical.Id, token);
        Assert.NotNull(reconciliation);
        Assert.Contains(new PeriodReconciliationLine("electricity", 480m, 480m, 0m, 20m), reconciliation.Totals);
        Assert.Equal(20m, Assert.Single(reconciliation.Details, row => row.ObligationId == electricityObligation).Excess);
        Assert.All(reconciliation.Totals, line =>
        {
            Assert.Equal(line.Charged, line.Settled + line.Outstanding);
            Assert.Equal(line.Charged, reconciliation.Details.Where(row => row.Kind == line.Kind).Sum(row => row.Charged));
        });
        Assert.Null(await billing.ReconcilePeriodAsync(foreign, historical.Id, token));
        Assert.Null(await billing.ReconcilePeriodAsync(community, Guid.NewGuid(), token));
        var paidObligation = paidDesk.GetProperty("obligations").EnumerateArray()
            .Single(item => item.GetProperty("id").GetGuid() == electricityObligation);
        Assert.Equal(0m, paidObligation.GetProperty("outstanding").GetDecimal());
        Assert.Equal(20m, paidObligation.GetProperty("excessApplied").GetDecimal());
        Assert.Equal(0, paidObligation.GetProperty("overpayments").GetArrayLength());
        var recognize = new OverpaymentInput(Guid.NewGuid(), electricityObligation, 10m, "Synthetic recognition");
        var recognitionPlan = await billing.PreviewOverpaymentAsync(community, recognize, token);
        Assert.Equal((20m, 0m, 20m), (recognitionPlan.Excess, recognitionPlan.Recognized, recognitionPlan.Available));
        Assert.Equal("NotFound", (await billing.PreviewOverpaymentAsync(foreign, recognize, token)).Outcome);
        Assert.Equal("ExcessExceeded", (await billing.PreviewOverpaymentAsync(community, recognize with { Amount = 21m }, token)).Outcome);
        var rivalRecognition = recognize with { RequestId = Guid.NewGuid() };
        var rivalRecognitionPlan = await billing.PreviewOverpaymentAsync(community, rivalRecognition, token);
        var recognitionRace = await Task.WhenAll(
            billing.RecognizeOverpaymentAsync(community, recognize, recognitionPlan.Digest!, Actor(), token),
            billing.RecognizeOverpaymentAsync(community, rivalRecognition, rivalRecognitionPlan.Digest!, Actor(), token));
        Assert.Single(recognitionRace, item => item.Outcome == "Recognized");
        Assert.Single(recognitionRace, item => item.Outcome == "StalePreview");
        var replay = recognitionRace[0].Id == recognize.RequestId
            ? (recognize, recognitionPlan) : (rivalRecognition, rivalRecognitionPlan);
        Assert.Equal("Replayed", (await billing.RecognizeOverpaymentAsync(community, replay.Item1,
            replay.Item2.Digest!, Actor(), token)).Outcome);
        var moveExcess = new ReallocationInput(Guid.NewGuid(), extraPayment.RequestId, extraAllocation.RequestId, false,
            electricityObligation, obligation, 20m, "Synthetic excess transfer");
        Assert.Equal("RecognizedOverpayment", (await billing.PreviewReallocationAsync(community, moveExcess, token)).Outcome);
        moveExcess = moveExcess with { Amount = 10m };
        var movePlan = await billing.PreviewReallocationAsync(community, moveExcess, token);
        Assert.Equal("Reallocated", (await billing.ReallocateAsync(community, moveExcess, movePlan.Digest!, Actor(), token)).Outcome);
        var settled = await billing.PaymentDeskAsync(community, token);
        Assert.Equal(10m, settled.GetProperty("obligations").EnumerateArray()
            .Single(item => item.GetProperty("id").GetGuid() == electricityObligation).GetProperty("excessApplied").GetDecimal());
        Assert.Equal(25m, settled.GetProperty("payments").EnumerateArray()
            .Single(item => item.GetProperty("id").GetGuid() == extraPayment.RequestId).GetProperty("available").GetDecimal());

        var advancePayment = payment with { RequestId = Guid.NewGuid() };
        Assert.Equal("Recorded", (await billing.RecordPaymentAsync(community, advancePayment, Actor(), token)).Outcome);
        var reserve = new AdvanceInput(Guid.NewGuid(), advancePayment.RequestId, null, 200m, "Synthetic future dues");
        var reservePlan = await billing.PreviewAdvanceAsync(community, reserve, token);
        Assert.Equal("Ready", reservePlan.Outcome);
        Assert.Equal("NotFound", (await billing.PreviewAdvanceAsync(foreign, reserve, token)).Outcome);
        Assert.Equal("Reserved", (await billing.ConfirmAdvanceAsync(community, reserve, reservePlan.Digest!, Actor(), token)).Outcome);
        Assert.Equal("Replayed", (await billing.ConfirmAdvanceAsync(community, reserve, reservePlan.Digest!, Actor(), token)).Outcome);
        Assert.Equal("NotFound", (await billing.PreviewAdvanceAsync(community,
            new(Guid.NewGuid(), reserve.RequestId, electricityObligation, 10m, "Wrong kind"), token)).Outcome);

        // Prepare a later posted membership obligation for the same payer.
        var fee = Guid.NewGuid();
        await using var laterPeriod = source.CreateCommand("""
            INSERT INTO community_billing.posted_period
                (community_id,id,starts_on,ends_on,calculated_on,due_on,digest,snapshot,admission_id,account_id,subject_id,basis)
            VALUES (@community,@fee,'2030-01-01','2030-02-01','2030-02-01','2030-02-15',repeat('A',64),'{}',@fee,@fee,@fee,'synthetic');
            INSERT INTO community_billing.accrual (community_id,id,period_id,personal_account_id,debtor_id,kind,amount_uah)
            SELECT @community,@fee,@fee,a.personal_account_id,@payer,'member-fee',150
            FROM community_billing.accrual a WHERE (a.community_id,a.debtor_id)=(@community,@payer) LIMIT 1;
            INSERT INTO community_billing.obligation (community_id,id,accrual_id) VALUES (@community,@fee,@fee);
            """);
        laterPeriod.Parameters.AddWithValue("community", community);
        laterPeriod.Parameters.AddWithValue("fee", fee);
        laterPeriod.Parameters.AddWithValue("payer", payer);
        await laterPeriod.ExecuteNonQueryAsync(token);
        var apply = new AdvanceInput(Guid.NewGuid(), reserve.RequestId, fee, 150m, "Synthetic application");
        var applyPlan = await billing.PreviewAdvanceAsync(community, apply, token);
        Assert.Equal((200m, (decimal?)150m), (applyPlan.Available, applyPlan.Outstanding));
        var release = new AdvanceInput(Guid.NewGuid(), reserve.RequestId, null, 50m, "Synthetic change of purpose", Release: true);
        var earlyReleasePlan = await billing.PreviewAdvanceAsync(community, release, token);
        await using var rejectAdvance = source.CreateCommand("""
            ALTER TABLE community_billing.member_fee_advance_application ADD CONSTRAINT reject_advance CHECK (false);
            """);
        await rejectAdvance.ExecuteNonQueryAsync(token);
        await Assert.ThrowsAsync<PostgresException>(() =>
            billing.ConfirmAdvanceAsync(community, apply, applyPlan.Digest!, Actor(), token));
        Assert.Equal(applyPlan, await billing.PreviewAdvanceAsync(community, apply, token));
        await using var allowAdvance = source.CreateCommand("""
            ALTER TABLE community_billing.member_fee_advance_application DROP CONSTRAINT reject_advance;
            """);
        await allowAdvance.ExecuteNonQueryAsync(token);
        var rivalApplication = apply with { RequestId = Guid.NewGuid() };
        var rivalApplicationPlan = await billing.PreviewAdvanceAsync(community, rivalApplication, token);
        var applicationRace = await Task.WhenAll(
            billing.ConfirmAdvanceAsync(community, apply, applyPlan.Digest!, Actor(), token),
            billing.ConfirmAdvanceAsync(community, rivalApplication, rivalApplicationPlan.Digest!, Actor(), token));
        Assert.Single(applicationRace, item => item.Outcome == "Applied");
        Assert.Single(applicationRace, item => item.Outcome == "StalePreview");
        var balances = await billing.PaymentDeskAsync(community, token);
        var paymentRow = balances.GetProperty("payments").EnumerateArray()
            .Single(item => item.GetProperty("id").GetGuid() == advancePayment.RequestId);
        Assert.Equal(100m, paymentRow.GetProperty("available").GetDecimal());
        Assert.Equal(50m, Assert.Single(paymentRow.GetProperty("advances").EnumerateArray()).GetProperty("available").GetDecimal());
        Assert.Equal(0m, balances.GetProperty("obligations").EnumerateArray()
            .Single(item => item.GetProperty("id").GetGuid() == fee).GetProperty("outstanding").GetDecimal());
        Assert.Equal("StalePreview", (await billing.ConfirmAdvanceAsync(community, release, earlyReleasePlan.Digest!, Actor(), token)).Outcome);
        Assert.Equal("NotFound", (await billing.PreviewAdvanceAsync(foreign, release, token)).Outcome);
        Assert.Equal("AmountExceeded", (await billing.PreviewAdvanceAsync(community, release with { Amount = 51m }, token)).Outcome);
        var releasePlan = await billing.PreviewAdvanceAsync(community, release, token);
        var rivalRelease = release with { RequestId = Guid.NewGuid() };
        var rivalReleasePlan = await billing.PreviewAdvanceAsync(community, rivalRelease, token);
        var releaseRace = await Task.WhenAll(
            billing.ConfirmAdvanceAsync(community, release, releasePlan.Digest!, Actor(), token),
            billing.ConfirmAdvanceAsync(community, rivalRelease, rivalReleasePlan.Digest!, Actor(), token));
        Assert.Single(releaseRace, item => item.Outcome == "Released");
        Assert.Single(releaseRace, item => item.Outcome == "StalePreview");
        var released = releaseRace[0].Id == release.RequestId ? (release, releasePlan) : (rivalRelease, rivalReleasePlan);
        Assert.Equal("Replayed", (await billing.ConfirmAdvanceAsync(community, released.Item1, released.Item2.Digest!, Actor(), token)).Outcome);
        var finalDesk = await billing.PaymentDeskAsync(community, token);
        var finalPayment = finalDesk.GetProperty("payments").EnumerateArray()
            .Single(item => item.GetProperty("id").GetGuid() == advancePayment.RequestId);
        Assert.Equal(150m, finalPayment.GetProperty("available").GetDecimal());
        var finalAdvance = Assert.Single(finalPayment.GetProperty("advances").EnumerateArray());
        Assert.Equal(0m, finalAdvance.GetProperty("available").GetDecimal());
        Assert.Equal(50m, Assert.Single(finalAdvance.GetProperty("releases").EnumerateArray()).GetProperty("amount").GetDecimal());
        Assert.Equal(0m, finalDesk.GetProperty("obligations").EnumerateArray()
            .Single(item => item.GetProperty("id").GetGuid() == fee).GetProperty("outstanding").GetDecimal());

        var secondReserve = reserve with { RequestId = Guid.NewGuid(), Amount = 150m };
        var secondReservePlan = await billing.PreviewAdvanceAsync(community, secondReserve, token);
        Assert.Equal("Reserved", (await billing.ConfirmAdvanceAsync(community, secondReserve,
            secondReservePlan.Digest!, Actor(), token)).Outcome);
        var secondFee = Guid.NewGuid();
        laterPeriod.CommandText = laterPeriod.CommandText.Replace("2030-", "2031-");
        laterPeriod.Parameters["fee"].Value = secondFee;
        await laterPeriod.ExecuteNonQueryAsync(token);
        var directory = await billing.ListPostedPeriodsAsync(community, token);
        Assert.Equal(new[] { secondFee, fee, historical.Id }, directory.Select(entry => entry.Id));
        Assert.Equal(new DateOnly(2031, 2, 15), directory[0].DueOn);
        Assert.Empty(await billing.ListPostedPeriodsAsync(foreign, token));
        var secondPlot = (await register.ListAsync(community, token)).Single(entry => entry.PlotId != plot.PlotId);
        Assert.Equal(ElectricitySetupOutcome.Created,
            await electricity.SetupAsync(community, secondPlot.PlotId, "Second billing meter", until, Actor(), token));
        var secondInstallation = Assert.Single(await electricity.InstallationsAsync(community, secondPlot.PlotId, token));
        await electricity.RecognizeAsync(community, secondInstallation.Id, until, 0m, nextWaterPeriod.Until, Actor(), token);
        await electricity.RecognizeAsync(community, secondInstallation.Id, nextWaterPeriod.Until, 1m, nextWaterPeriod.Until, Actor(), token);
        var nextWaterPreview = await billing.PreviewAsync(community, nextWaterPeriod, token, includeWater: true);
        Assert.True(nextWaterPreview.Plan.Ready);
        Assert.Equal("StalePreview", (await billing.PostAsync(community, nextWaterPeriod, nextWaterPreview.Digest,
            Actor(), token)).Outcome);
        var waterPosting = await billing.PostAsync(community, nextWaterPeriod, nextWaterPreview.Digest,
            Actor(), token, includeWater: true);
        Assert.Equal("Posted", waterPosting.Outcome);
        Assert.Equal("Replayed", (await billing.PostAsync(community, nextWaterPeriod, nextWaterPreview.Digest,
            Actor(), token, includeWater: true)).Outcome);
        var waterPeriodId = waterPosting.Result!.Id;
        var waterBefore = (await billing.ReconcilePeriodAsync(community, waterPeriodId, token))!;
        var waterObligation = Assert.Single(waterBefore.Details, row => row.Kind == "water");
        Assert.Equal(50m, waterObligation.Charged);

        var waterPayment = new PaymentInput(Guid.NewGuid(), Assert.Single(nextWaterPreview.Plan.Lines, line => line.Water is not null).DebtorId!.Value,
            nextWaterPeriod.Until, 30m, "Synthetic water payment");
        Assert.Equal("Recorded", (await billing.RecordPaymentAsync(community, waterPayment, Actor(), token)).Outcome);
        var waterAllocation = new AllocationInput(Guid.NewGuid(), waterPayment.RequestId, "Synthetic water allocation",
            [new(waterObligation.ObligationId, 30m)]);
        var waterAllocationPreview = await billing.PreviewAllocationAsync(community, waterAllocation, token);
        Assert.Equal("Allocated", (await billing.AllocateAsync(community, waterAllocation, waterAllocationPreview.Digest!,
            Actor(), token)).Outcome);
        var waterAfter = (await billing.ReconcilePeriodAsync(community, waterPeriodId, token))!;
        Assert.Contains(new PeriodReconciliationLine("water", 50m, 30m, 20m, 0m), waterAfter.Totals);
        Assert.Null(await billing.ReconcilePeriodAsync(foreign, waterPeriodId, token));
        var applyAll = apply with { RequestId = Guid.NewGuid(), SourceId = secondReserve.RequestId, ObligationId = secondFee };
        var releaseSome = release with { RequestId = Guid.NewGuid(), SourceId = secondReserve.RequestId };
        var applyAllPlan = await billing.PreviewAdvanceAsync(community, applyAll, token);
        var releaseSomePlan = await billing.PreviewAdvanceAsync(community, releaseSome, token);
        Assert.Equal("Ready", applyAllPlan.Outcome);
        Assert.Equal("Ready", releaseSomePlan.Outcome);
        var mixedRace = await Task.WhenAll(
            billing.ConfirmAdvanceAsync(community, applyAll, applyAllPlan.Digest!, Actor(), token),
            billing.ConfirmAdvanceAsync(community, releaseSome, releaseSomePlan.Digest!, Actor(), token));
        Assert.Single(mixedRace, item => item.Outcome is "Applied" or "Released");
        Assert.Single(mixedRace, item => item.Outcome == "StalePreview");
    }

    private const string PostgreSqlImage =
        "postgres:18.6@sha256:7341002d2b8c7c5bdd7542a671a95b36196c0b5b888daf454ae4fc33ba5346d7";

    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder(PostgreSqlImage).Build();

    public ValueTask InitializeAsync() => new(_postgres.StartAsync());

    public ValueTask DisposeAsync() => new(_postgres.DisposeAsync().AsTask());

    [Fact]
    public async Task Electricity_recognition_serializes_same_day_and_keeps_installations_scoped()
    {
        var token = TestContext.Current.CancellationToken;
        await using var source = NpgsqlDataSource.Create(_postgres.GetConnectionString());
        foreach (var file in new[] { "001_manual_register.sql", "002_ownership_correction.sql",
                     "009_electricity_readings.sql", "010_electricity_replacement.sql", "011_electricity_register_channels.sql",
                     "012_common_electricity_points.sql", "013_meter_installation_details.sql",
                     "014_electricity_metering_trees.sql", "015_electricity_reading_import_source.sql", "016_manual_water.sql",
                     "029_water_topology.sql", "030_water_installation_history.sql", "031_water_reading_import_source.sql",
                     "017_regular_billing.sql", "032_water_tariff.sql", "034_water_meter_verification.sql" })
        {
            var sql = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, file), token);
            await using var migration = source.CreateCommand(sql);
            await migration.ExecuteNonQueryAsync(token);
        }

        var community = Guid.NewGuid();
        var foreign = Guid.NewGuid();
        var register = new ManualRegister(new PostgresRegisterStore(source));
        await register.CreateAsync(community, null, "Synthetic owner", "01", "001", token);
        var plot = Assert.Single(await register.ListAsync(community, token));
        var store = new PostgresElectricityStore(source);
        var starts = new DateOnly(2026, 1, 1);
        var today = starts.AddDays(30);
        var account = Guid.NewGuid();
        var subject = Guid.NewGuid();
        ElectricityActor Actor() => new(account, subject, Guid.NewGuid(), "synthetic");
        Assert.Equal(ElectricitySetupOutcome.MissingPlot, await store.SetupAsync(foreign, plot.PlotId, "M1", starts, Actor(), token));
        Assert.Equal(ElectricitySetupOutcome.Created, await store.SetupAsync(community, plot.PlotId, "M1", starts, Actor(), token));
        Assert.Equal(ElectricitySetupOutcome.Conflict, await store.SetupAsync(community, plot.PlotId, "M2", starts, Actor(), token));
        var installation = Assert.IsType<ElectricityInstallation>(Assert.Single(await store.ListPlotsAsync(community, token)).Installation);
        Assert.Null(await store.SeriesAsync(foreign, installation.Id, token));
        Assert.Equal(ReadingOutcome.NotFound, (await store.RecognizeAsync(foreign, installation.Id,
            starts, 1m, today, Actor(), token)).Outcome);
        var replies = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ =>
            store.RecognizeAsync(community, installation.Id, starts, 10m, today, Actor(), token)));
        Assert.Contains(replies, reply => reply.Outcome == ReadingOutcome.Recognized);
        Assert.Contains(replies, reply => reply.Outcome == ReadingOutcome.AlreadyRecorded);
        Assert.Equal(replies[0].ReadingId, replies[1].ReadingId);
        Assert.Empty(Assert.IsType<ElectricitySeries>(await store.SeriesAsync(community, installation.Id, token)).Intervals);

        Assert.Equal(ReadingOutcome.Recognized, (await store.RecognizeAsync(community, installation.Id,
            starts.AddDays(2), 12.345m, today, Actor(), token)).Outcome);
        Assert.Equal(ReadingOutcome.Decreasing, (await store.RecognizeAsync(community, installation.Id,
            starts.AddDays(1), 13m, today, Actor(), token)).Outcome);
        Assert.Equal(ReadingOutcome.Recognized, (await store.RecognizeAsync(community, installation.Id,
            starts.AddDays(1), 10m, today, Actor(), token)).Outcome);
        var series = Assert.IsType<ElectricitySeries>(await store.SeriesAsync(community, installation.Id, token));
        Assert.Equal(3, series.Readings.Count);
        Assert.Equal(new[] { 0m, 2.345m }, series.Intervals.Select(interval => interval.Value));
        Assert.All(series.Readings, reading => Assert.Equal((account, subject), (reading.AccountId, reading.SubjectId)));

        var replacement = new ElectricityReplacement(Guid.NewGuid(), installation.Id, starts.AddDays(4), "M2", "Synthetic replacement");
        Assert.Equal(ElectricityReplacementOutcome.Missing,
            (await store.ReplaceAsync(foreign, replacement, today, Actor(), token)).Outcome);
        Assert.Equal(ElectricityReplacementOutcome.ExistingReading,
            (await store.ReplaceAsync(community, replacement with { EffectiveOn = starts.AddDays(2) }, today, Actor(), token)).Outcome);
        Assert.Equal(ElectricityReplacementOutcome.Conflict,
            (await store.ReplaceAsync(community, replacement with { Designation = "M1" }, today, Actor(), token)).Outcome);
        var unchanged = Assert.Single(await store.InstallationsAsync(community, plot.PlotId, token));
        Assert.Equal(installation.Id, unchanged.Id);
        Assert.Null(unchanged.EndsBefore);

        var replacements = await Task.WhenAll(
            store.ReplaceAsync(community, replacement, today, Actor(), token),
            store.ReplaceAsync(community, replacement, today, Actor(), token));
        Assert.Contains(replacements, result => result.Outcome == ElectricityReplacementOutcome.Replaced);
        Assert.Contains(replacements, result => result.Outcome == ElectricityReplacementOutcome.Replayed);
        Assert.Equal(replacements[0].InstallationId, replacements[1].InstallationId);
        var nextId = Assert.IsType<Guid>(replacements[0].InstallationId);
        Assert.Equal(ElectricityReplacementOutcome.Conflict,
            (await store.ReplaceAsync(community, replacement with { Reason = "Different" }, today, Actor(), token)).Outcome);
        Assert.Equal(ReadingOutcome.OutsideInstallation, (await store.RecognizeAsync(community, installation.Id,
            replacement.EffectiveOn, 20m, today, Actor(), token)).Outcome);
        Assert.Equal(ReadingOutcome.Recognized, (await store.RecognizeAsync(community, nextId,
            replacement.EffectiveOn, 1m, today, Actor(), token)).Outcome);
        var history = await store.InstallationsAsync(community, plot.PlotId, token);
        Assert.Equal(new[] { nextId, installation.Id }, history.Select(entry => entry.Id));
        Assert.All(history, entry => Assert.Equal(installation.PointId, entry.PointId));
        Assert.Equal(replacement.EffectiveOn, history[1].EndsBefore);
        Assert.Equal(replacement.Reason, history[0].Replacement?.Reason);
        Assert.Empty(Assert.IsType<ElectricitySeries>(await store.SeriesAsync(community, nextId, token)).Intervals);
        Assert.Equal(3, Assert.IsType<ElectricitySeries>(await store.SeriesAsync(community, installation.Id, token)).Readings.Count);
        Assert.Equal(ReadingOutcome.Recognized, (await store.RecognizeAsync(community, installation.Id,
            starts.AddDays(3), 13m, today, Actor(), token)).Outcome);

        var boundary = starts.AddDays(5);
        var nextReplacement = new ElectricityReplacement(Guid.NewGuid(), nextId, boundary, "M3", "Concurrent replacement");
        var replaceTask = store.ReplaceAsync(community, nextReplacement, today, Actor(), token);
        var recognizeTask = store.RecognizeAsync(community, nextId, boundary, 2m, today, Actor(), token);
        Assert.Contains(((await replaceTask).Outcome, (await recognizeTask).Outcome), new[]
        {
            (ElectricityReplacementOutcome.Replaced, ReadingOutcome.OutsideInstallation),
            (ElectricityReplacementOutcome.ExistingReading, ReadingOutcome.Recognized),
        });

        await register.CreateAsync(community, null, "Synthetic dual owner", "02", "002", token);
        var dualPlot = Assert.Single(await store.ListPlotsAsync(community, token), item => item.Number == "02");
        var details = new MeterInstallationDetails("Test model", "00041", "Synthetic substation", starts.AddDays(-1), "00082", 40);
        Assert.Equal(ElectricitySetupOutcome.Created,
            await store.SetupAsync(community, dualPlot.Id, "D1", starts, Actor(), token, ManualElectricity.Dual, details));
        var dualId = Assert.IsType<ElectricityInstallation>(
            Assert.Single(await store.InstallationsAsync(community, dualPlot.Id, token))).Id;
        Task<ElectricityRecognition> Recognize(DateOnly date, decimal value, string channel) =>
            store.RecognizeAsync(community, dualId, date, value, today, Actor(), token, channel);
        var sameDay = await Task.WhenAll(Recognize(starts, 100, ManualElectricity.Day),
            Recognize(starts, 20, ManualElectricity.Night));
        Assert.All(sameDay, result => Assert.Equal(ReadingOutcome.Recognized, result.Outcome));
        Assert.Equal(ReadingOutcome.UnsupportedChannel, (await Recognize(starts, 120, ManualElectricity.Total)).Outcome);
        Assert.Equal(sameDay[0].ReadingId, (await Recognize(starts, 100, ManualElectricity.Day)).ReadingId);
        Assert.Equal(ReadingOutcome.DateConflict, (await Recognize(starts, 101, ManualElectricity.Day)).Outcome);
        await Recognize(starts.AddDays(2), 106, ManualElectricity.Day);
        await Recognize(starts.AddDays(2), 23, ManualElectricity.Night);
        var combined = Assert.Single((await store.SeriesAsync(community, dualId, token))!.CombinedIntervals);
        Assert.Equal(360m, combined.Value);
        Assert.Equal(240m, combined.Day.Value);
        Assert.Equal(120m, combined.Night.Value);
        Assert.Equal(ReadingOutcome.Decreasing, (await Recognize(starts.AddDays(1), 107, ManualElectricity.Day)).Outcome);
        await Recognize(starts.AddDays(1), 103, ManualElectricity.Day);
        Assert.Empty((await store.SeriesAsync(community, dualId, token))!.CombinedIntervals);
        var replacementDual = await store.ReplaceAsync(community,
            new(Guid.NewGuid(), dualId, starts.AddDays(3), "D2", "Synthetic dual replacement"), today, Actor(), token);
        Assert.Equal(ElectricityReplacementOutcome.Replaced, replacementDual.Outcome);
        var newDual = (await store.InstallationsAsync(community, dualPlot.Id, token))[0];
        Assert.Equal(ManualElectricity.Dual, newDual.RegisterMode);
        Assert.Equal(MeterInstallationDetails.Legacy, newDual.Details);
        Assert.Empty((await store.SeriesAsync(community, newDual.Id, token))!.Intervals);

        var common = new CommonElectricityPoint(Guid.NewGuid(), "Feeder A", "Input of branch A");
        var secondCommon = new CommonElectricityPoint(Guid.NewGuid(), "Feeder B", "Input of branch B");
        var attempts = await Task.WhenAll(
            store.SetupCommonAsync(community, common, "Common A", starts, Actor(), token, ManualElectricity.Total),
            store.SetupCommonAsync(community, common with { Id = Guid.NewGuid(), Designation = "feeder a" },
                "Other meter", starts, Actor(), token, ManualElectricity.Total));
        Assert.Contains(ElectricitySetupOutcome.Created, attempts);
        Assert.Contains(ElectricitySetupOutcome.Conflict, attempts);
        Assert.Equal(ElectricitySetupOutcome.Created,
            await store.SetupCommonAsync(community, secondCommon, "Common B", starts, Actor(), token, ManualElectricity.Total, details));
        var points = await store.ListCommonPointsAsync(community, token);
        Assert.Equal(2, points.Count);
        Assert.Equal(2, (await register.ListAsync(community, token)).Count);
        Assert.Empty(await store.ListCommonPointsAsync(foreign, token));
        Assert.Empty(await store.CommonInstallationsAsync(foreign, secondCommon.Id, token));
        var shared = Assert.Single(await store.CommonInstallationsAsync(community, secondCommon.Id, token));
        var station = new TopologySubstation(Guid.NewGuid(), "TP 1");
        var root = points.Single(point => point.Id != secondCommon.Id);
        TopologyPlacement[] tree = [new(root.Id, 0, null, station.Id), new(shared.PointId, 1, root.Id, null),
            new(installation.PointId, 2, shared.PointId, null)];
        Assert.Equal(TopologyPublicationOutcome.InvalidTree,
            await store.PublishTopologyAsync(foreign, starts, [station], tree, Actor(), token));
        Assert.Equal(TopologyPublicationOutcome.InvalidTree,
            await store.PublishTopologyAsync(community, starts, [station], [tree[0], tree[2]], Actor(), token));
        Assert.Null(await store.TopologyOnAsync(community, starts, token));
        var publications = await Task.WhenAll(
            store.PublishTopologyAsync(community, starts, [station], tree, Actor(), token),
            store.PublishTopologyAsync(community, starts, [station], tree, Actor(), token));
        Assert.Contains(TopologyPublicationOutcome.Published, publications);
        Assert.Contains(TopologyPublicationOutcome.DateConflict, publications);
        Assert.Null(await store.TopologyOnAsync(community, starts.AddDays(-1), token));
        Assert.Null(await store.TopologyOnAsync(foreign, starts, token));
        Assert.Empty(await store.InstallationsAsync(community, secondCommon.Id, token));
        await store.RecognizeAsync(community, shared.Id, starts, 100, today, Actor(), token);
        await store.RecognizeAsync(community, shared.Id, starts.AddDays(1), 103, today, Actor(), token);
        var raw = (await store.SeriesAsync(community, shared.Id, token))!;
        Assert.Equal(new[] { 100m, 103m }, raw.Readings.Select(item => item.Value));
        Assert.Equal(120m, Assert.Single(raw.Intervals).Value);
        Assert.Equal(details, shared.Details);
        var replacementDetails = details with { SerialNumber = "00042", SealSerialNumber = "00083", Multiplier = 1 };
        var commonReplacement = new ElectricityReplacement(Guid.NewGuid(), shared.Id, starts.AddDays(2), "Common B2",
            "Synthetic replacement", replacementDetails);
        var replaced = await store.ReplaceAsync(community, commonReplacement, today, Actor(), token);
        Assert.Equal(ElectricityReplacementOutcome.Replaced, replaced.Outcome);
        Assert.Equal(ElectricityReplacementOutcome.Replayed,
            (await store.ReplaceAsync(community, commonReplacement with
                { Details = replacementDetails with { Multiplier = 1.000000m } }, today, Actor(), token)).Outcome);
        Assert.Equal(ElectricityReplacementOutcome.Conflict,
            (await store.ReplaceAsync(community, commonReplacement with
                { Details = replacementDetails with { Multiplier = 2 } }, today, Actor(), token)).Outcome);
        var installations = await store.CommonInstallationsAsync(community, secondCommon.Id, token);
        Assert.Equal(replacementDetails, installations[0].Details);
        Assert.Equal(details, installations[1].Details);
        Assert.Empty((await store.SeriesAsync(community, installations[0].Id, token))!.Readings);
        Assert.Equal(ReadingOutcome.OutsideInstallation,
            (await store.RecognizeAsync(community, shared.Id, commonReplacement.EffectiveOn,
                104m, today, Actor(), token)).Outcome);
        var replacementStart = await store.RecognizeAsync(community, installations[0].Id,
            commonReplacement.EffectiveOn, 1m, today, Actor(), token);
        var replacementEnd = await store.RecognizeAsync(community, installations[0].Id,
            commonReplacement.EffectiveOn.AddDays(1), 4m, today, Actor(), token);
        Assert.Equal(ReadingOutcome.Recognized, replacementStart.Outcome);
        Assert.Equal(ReadingOutcome.Recognized, replacementEnd.Outcome);
        var replacementSeries = (await store.SeriesAsync(community, installations[0].Id, token))!;
        Assert.Equal(new[] { 1m, 4m }, replacementSeries.Readings.Select(reading => reading.Value));
        var replacementInterval = Assert.Single(replacementSeries.Intervals);
        Assert.Equal((replacementStart.ReadingId, replacementEnd.ReadingId),
            (replacementInterval.FromReadingId, replacementInterval.ToReadingId));
        Assert.Equal((3m, 1m, "3"),
            (replacementInterval.Value, replacementInterval.Multiplier, replacementInterval.RawDeltaExact));
        var historicalSeries = (await store.SeriesAsync(community, shared.Id, token))!;
        Assert.Equal(raw.Readings.ToArray(), historicalSeries.Readings.ToArray());
        Assert.Equal(raw.Intervals.ToArray(), historicalSeries.Intervals.ToArray());
        var historicalInterval = Assert.Single(historicalSeries.Intervals);
        Assert.Equal((120m, 40m, "3"),
            (historicalInterval.Value, historicalInterval.Multiplier, historicalInterval.RawDeltaExact));
        var currentTree = Assert.IsType<ElectricityTopology>(await store.TopologyOnAsync(community, starts.AddDays(2), token));
        Assert.Equal(shared.PointId, currentTree.Points.Single(point => point.Id == installation.PointId).ParentPointId);
        Assert.Equal(shared.PointId, installations[0].PointId);
        Assert.Equal(TopologyPublicationOutcome.Published, await store.PublishTopologyAsync(community, starts.AddDays(3),
            [station], [tree[0], tree[1] with { Depth = 0, ParentPointId = null, SubstationId = station.Id }], Actor(), token));
        Assert.Equal(2, (await store.TopologyOnAsync(community, starts.AddDays(3), token))!.Points.Count(point => point.Depth == 0));
        Assert.Equal(3, (await store.TopologyOnAsync(community, starts.AddDays(2), token))!.Points.Count);
        Assert.Equal(120m, Assert.Single((await store.SeriesAsync(community, shared.Id, token))!.Intervals).Value);
        var importedPoint = new CommonElectricityPoint(Guid.NewGuid(), "CSV feeder", "Synthetic CSV feeder");
        Assert.Equal(ElectricitySetupOutcome.Created, await store.SetupCommonAsync(community, importedPoint,
            "CSV meter", starts, Actor(), token, ManualElectricity.Dual, details));
        var importedInstallation = Assert.Single(await store.CommonInstallationsAsync(community, importedPoint.Id, token));
        var initial = new ElectricityImportRow(2, importedInstallation.Id, starts, ManualElectricity.Day, 100m);
        var final = initial with { Line = 3, MeasuredOn = starts.AddDays(3), Value = 103m };
        Assert.Equal(ReadingOutcome.NotFound, (await store.PreviewImportAsync(foreign, initial, today, token)).Outcome);
        var preview = await store.PreviewImportAsync(community, initial, today, token);
        Assert.Equal((ReadingOutcome.Recognized, "CSV meter"), (preview.Outcome, preview.MeterDesignation));
        Assert.Empty((await store.SeriesAsync(community, importedInstallation.Id, token))!.Readings);
        var firstImport = await store.RecognizeImportAsync(community, initial, today, Actor(), token);
        Assert.Equal(ReadingOutcome.Recognized, firstImport.Outcome);
        Assert.Equal(ReadingOutcome.Recognized, (await store.RecognizeImportAsync(community, final, today, Actor(), token)).Outcome);
        var repeatedImport = await store.RecognizeImportAsync(community, initial, today, Actor(), token);
        Assert.Equal((ReadingOutcome.AlreadyRecorded, firstImport.ReadingId), (repeatedImport.Outcome, repeatedImport.ReadingId));
        Assert.Equal(ReadingOutcome.DateConflict,
            (await store.RecognizeImportAsync(community, initial with { Value = 101m }, today, Actor(), token)).Outcome);
        Assert.Equal(ReadingOutcome.Decreasing,
            (await store.RecognizeImportAsync(community, final with { MeasuredOn = starts.AddDays(2), Value = 104m },
                today, Actor(), token)).Outcome);
        Assert.Equal(ReadingOutcome.Recognized,
            (await store.RecognizeImportAsync(community, final with { MeasuredOn = starts.AddDays(2), Value = 101m },
                today, Actor(), token)).Outcome);
        var imported = (await store.SeriesAsync(community, importedInstallation.Id, token))!;
        Assert.Equal(120m, imported.Intervals.Sum(interval => interval.Value));
        Assert.All(imported.Readings, reading => Assert.Equal("csv-import", reading.Source));
        var water = new PostgresWaterStore(source);
        var waterSetup = new WaterSetup(Guid.NewGuid(), plot.PlotId, "", null, "Plot water", starts);
        Assert.Equal(ElectricitySetupOutcome.MissingPlot, await water.SetupAsync(foreign, waterSetup, Actor(), token));
        Assert.Equal(ElectricitySetupOutcome.Created, await water.SetupAsync(community, waterSetup, Actor(), token));
        Assert.Equal(ElectricitySetupOutcome.Conflict, await water.SetupAsync(community, waterSetup, Actor(), token));
        Assert.Equal(ElectricitySetupOutcome.Created, await water.SetupAsync(community,
            new(Guid.NewGuid(), null, "Water main", "Pump outlet", "Water meter", starts), Actor(), token));
        Assert.Empty(await water.ListAsync(foreign, token));
        var waterPoints = await water.ListAsync(community, token);
        var waterMeter = waterPoints.Single(p => p.PlotId is null).InstallationId;
        var waterRoot = waterPoints.Single(p => p.PlotId is null).Id;
        var leaf = waterSetup.PointId;
        Assert.Null(await water.TopologyOnAsync(community, starts, token));
        Assert.Equal(TopologyPublicationOutcome.Published, await water.PublishTopologyAsync(community, starts, waterRoot,
            new Dictionary<Guid, Guid> { [leaf] = waterRoot }, Actor(), token));
        var street = Guid.NewGuid();
        Assert.Equal(ElectricitySetupOutcome.Created, await water.SetupAsync(community,
            new(street, null, "Street water", "Street boundary", "Street meter", starts.AddDays(1)), Actor(), token));
        Assert.Equal(TopologyPublicationOutcome.InvalidTree, await water.PublishTopologyAsync(community, starts.AddDays(1), waterRoot,
            new Dictionary<Guid, Guid> { [leaf] = street, [street] = leaf }, Actor(), token));
        Assert.Equal(TopologyPublicationOutcome.InvalidTree, await water.PublishTopologyAsync(foreign, starts.AddDays(1), waterRoot,
            new Dictionary<Guid, Guid> { [leaf] = waterRoot }, Actor(), token));
        var links = new Dictionary<Guid, Guid> { [leaf] = street, [street] = waterRoot };
        var publishRace = await Task.WhenAll(
            water.PublishTopologyAsync(community, starts.AddDays(1), waterRoot, links, Actor(), token),
            water.PublishTopologyAsync(community, starts.AddDays(1), waterRoot, links, Actor(), token));
        Assert.Contains(TopologyPublicationOutcome.Published, publishRace);
        Assert.Contains(TopologyPublicationOutcome.DateConflict, publishRace);
        Assert.Contains(new WaterPlacement(leaf, waterRoot), (await water.TopologyOnAsync(community, starts, token))!.Points);
        Assert.Contains(new WaterPlacement(leaf, street), (await water.TopologyOnAsync(community, starts.AddDays(1), token))!.Points);
        Assert.Null(await water.TopologyOnAsync(foreign, starts.AddDays(1), token));
        Assert.Equal(new[] { starts.AddDays(1), starts }, await water.TopologyDatesAsync(community, token));
        Assert.Empty(await water.TopologyDatesAsync(foreign, token));
        Assert.Equal(2, waterPoints.Count);
        Assert.Empty((await water.SeriesAsync(community, waterPoints.Single(p => p.PlotId is not null).InstallationId, token))!.Readings);
        Assert.Null(await water.SeriesAsync(foreign, waterMeter, token));
        var waterFirst = await water.RecognizeAsync(community, waterMeter, starts, 10m, today, Actor(), token);
        Assert.Equal(ReadingOutcome.Recognized, waterFirst.Outcome);
        var waterRepeat = await water.RecognizeAsync(community, waterMeter, starts, 10m, today, Actor(), token);
        Assert.Equal((ReadingOutcome.AlreadyRecorded, waterFirst.ReadingId), (waterRepeat.Outcome, waterRepeat.ReadingId));
        Assert.Equal(ReadingOutcome.Recognized, (await water.RecognizeAsync(community, waterMeter, starts.AddDays(2),
            12.5m, today, Actor(), token)).Outcome);
        Assert.Equal("2.5", Assert.Single((await water.SeriesAsync(community, waterMeter, token))!.Intervals).ValueExact);
        Assert.Equal(ReadingOutcome.Decreasing, (await water.RecognizeAsync(community, waterMeter, starts.AddDays(1),
            13m, today, Actor(), token)).Outcome);
        Assert.Equal(ReadingOutcome.Recognized, (await water.RecognizeAsync(community, waterMeter, starts.AddDays(1),
            11m, today, Actor(), token)).Outcome);
        var waterBalanceStart = starts.AddDays(1);
        var end = starts.AddDays(2);
        Assert.Equal("NoTopology", (await water.BalanceAsync(foreign, waterBalanceStart, end, token)).Outcome);
        var changedBalance = await water.BalanceAsync(community, starts, end, token);
        Assert.Equal("TopologyChanged", changedBalance.Outcome);
        Assert.Equal(waterBalanceStart, changedBalance.SplitOn);
        var incomplete = await water.BalanceAsync(community, starts, waterBalanceStart, token);
        Assert.Equal("Ready", incomplete.Outcome);
        Assert.Null(Assert.Single(incomplete.Branches).Difference);
        Assert.True(Assert.Single(incomplete.Points, point => point.Id == leaf).MissingStart);
        var installed = await water.ListAsync(community, token);
        foreach (var (point, reading) in new[] { (street, 1m), (leaf, 0.75m) })
        {
            var meter = installed.Single(item => item.Id == point).InstallationId;
            Assert.Equal(ReadingOutcome.Recognized, (await water.RecognizeAsync(community, meter, waterBalanceStart, 0m, today, Actor(), token)).Outcome);
            Assert.Equal(ReadingOutcome.Recognized, (await water.RecognizeAsync(community, meter, end, reading, today, Actor(), token)).Outcome);
        }
        var balanced = await water.BalanceAsync(community, waterBalanceStart, end, token);
        Assert.Contains(new WaterBalanceBranch(waterRoot, 1m, 0.5m), balanced.Branches);
        Assert.Contains(new WaterBalanceBranch(street, 0.75m, 0.25m), balanced.Branches);
        var billing = new PostgresBillingStore(source);
        var waterAccount = Assert.Single(await billing.WaterBillingAccountsAsync(community, token));
        Assert.Empty(await billing.WaterBillingAccountsAsync(foreign, token));
        Assert.Null(await billing.PreviewWaterAsync(foreign, waterAccount.Id, waterBalanceStart, end, token));
        var withoutTariff = Assert.IsType<WaterChargePreview>(
            await billing.PreviewWaterAsync(community, waterAccount.Id, waterBalanceStart, end, token));
        Assert.Equal("MissingTariff", withoutTariff.Status);
        Assert.Equal(0.75m, withoutTariff.Volume);
        await using (var tariff = source.CreateCommand("""
            INSERT INTO community_billing.water_tariff (community_id,id,applicable_from,basis,rate_uah)
            VALUES (@community,@id,@date,'Synthetic water tariff',20);
            """))
        {
            tariff.Parameters.AddWithValue("community", community);
            tariff.Parameters.AddWithValue("id", Guid.NewGuid());
            tariff.Parameters.AddWithValue("date", starts);
            await tariff.ExecuteNonQueryAsync(token);
        }
        var quoted = Assert.IsType<WaterChargePreview>(
            await billing.PreviewWaterAsync(community, waterAccount.Id, waterBalanceStart, end, token));
        Assert.Equal("Ready", quoted.Status);
        Assert.Equal(15m, quoted.AmountUah);
        Assert.NotNull(quoted.OpeningReadingId);
        Assert.NotNull(quoted.ClosingReadingId);
        Assert.NotNull(quoted.TariffId);
        Assert.Equal("MissingBoundary",
            (await billing.PreviewWaterAsync(community, waterAccount.Id, starts, end, token))!.Status);
        var leafForPreview = installed.Single(point => point.Id == leaf).InstallationId;
        var zeroStart = starts;
        Assert.Equal(ReadingOutcome.Recognized,
            (await water.RecognizeAsync(community, leafForPreview, zeroStart, 0m, today, Actor(), token)).Outcome);
        var zeroQuote = Assert.IsType<WaterChargePreview>(
            await billing.PreviewWaterAsync(community, waterAccount.Id, zeroStart, waterBalanceStart, token));
        Assert.Equal("Ready", zeroQuote.Status);
        Assert.Equal(0m, zeroQuote.Volume);
        Assert.Equal(0m, zeroQuote.AmountUah);
        var waterReplacement = new WaterReplacement(Guid.NewGuid(), waterMeter, end.AddDays(1), "Replacement water meter", "Test");
        var waterReplaced = await water.ReplaceAsync(community, waterReplacement, today, Actor(), token);
        Assert.Equal(ElectricityReplacementOutcome.Replaced, waterReplaced.Outcome);
        Assert.Equal(new ElectricityReplacementResult(ElectricityReplacementOutcome.Replayed, waterReplaced.InstallationId),
            await water.ReplaceAsync(community, waterReplacement, today, Actor(), token));
        Assert.Equal(ElectricityReplacementOutcome.Conflict,
            (await water.ReplaceAsync(community, waterReplacement with { Reason = "Changed" }, today, Actor(), token)).Outcome);
        Assert.Equal(ReadingOutcome.OutsideInstallation,
            (await water.RecognizeAsync(community, waterMeter, waterReplacement.EffectiveOn, 13m, today, Actor(), token)).Outcome);
        Assert.Equal(ReadingOutcome.Recognized,
            (await water.RecognizeAsync(community, waterReplaced.InstallationId!.Value, waterReplacement.EffectiveOn, 1m, today, Actor(), token)).Outcome);
        var across = await water.BalanceAsync(community, end, waterReplacement.EffectiveOn, token);
        var rootAcross = Assert.Single(across.Points, point => point.Id == waterRoot);
        Assert.True(rootAcross.InstallationChanged);
        Assert.Null(rootAcross.Volume);
        Assert.Collection(await water.InstallationsAsync(community, waterRoot, token),
            current => Assert.Equal(waterReplaced.InstallationId, current.Id),
            past => Assert.Equal(waterReplacement.EffectiveOn, past.EndsBefore));
        var removedMeter = Assert.Single(await water.VerificationMetersAsync(community, token), meter => !meter.Active);
        var due = starts.AddYears(1);
        var verificationRace = await Task.WhenAll(
            water.VerifyMeterAsync(community, removedMeter.Id, starts, due, "Synthetic verification", Actor(), token),
            water.VerifyMeterAsync(community, removedMeter.Id, starts, due, "Synthetic verification", Actor(), token));
        Assert.Contains("Recorded", verificationRace);
        Assert.Contains("Replayed", verificationRace);
        Assert.Equal("Conflict",
            await water.VerifyMeterAsync(community, removedMeter.Id, starts, due.AddDays(1), "Synthetic verification", Actor(), token));
        Assert.Equal("NotFound",
            await water.VerifyMeterAsync(foreign, removedMeter.Id, starts, due, "Synthetic verification", Actor(), token));
        Assert.Empty(await water.VerificationMetersAsync(foreign, token));
        var verificationMeters = await water.VerificationMetersAsync(community, token);
        Assert.Equal(due, Assert.Single(verificationMeters.Single(meter => meter.Id == removedMeter.Id).History).DueOn);
        Assert.All(verificationMeters.Where(meter => meter.Active), meter => Assert.Empty(meter.History));

        var newWaterInstallation = waterReplaced.InstallationId!.Value;
        var opening = waterReplacement.EffectiveOn;
        var csv = $"""
            installation_id,measured_on,value_m3
            {newWaterInstallation},{opening:yyyy-MM-dd},2
            {newWaterInstallation},{opening.AddDays(2):yyyy-MM-dd},6
            {newWaterInstallation},{opening.AddDays(1):yyyy-MM-dd},4
            {waterMeter},{opening:yyyy-MM-dd},13
            """;
        var waterRows = ElectricityReadingImport.Parse(new StringReader(csv), water: true);
        var expected = new[] { ReadingOutcome.DateConflict, ReadingOutcome.Recognized,
            ReadingOutcome.Recognized, ReadingOutcome.OutsideInstallation };
        for (var index = 0; index < waterRows.Count; index++)
        {
            var row = Assert.IsType<ElectricityImportRow>(waterRows[index].Reading);
            var result = await water.RecognizeAsync(community, row.InstallationId, row.MeasuredOn, row.Value,
                today, Actor(), token, imported: true);
            Assert.Equal(expected[index], result.Outcome);
        }
        Assert.Equal(new[] { 1m, 4m, 6m },
            (await water.SeriesAsync(community, newWaterInstallation, token))!.Readings.Select(reading => reading.Value));

        var leafInstallation = installed.Single(point => point.Id == leaf).InstallationId;
        var leafReplacement = waterReplacement with
        {
            RequestId = Guid.NewGuid(), InstallationId = leafInstallation, Designation = "Leaf replacement"
        };
        var competingReplacements = await Task.WhenAll(
            water.ReplaceAsync(community, leafReplacement, today, Actor(), token),
            water.ReplaceAsync(community, leafReplacement with { RequestId = Guid.NewGuid(), Designation = "Other leaf meter" },
                today, Actor(), token));
        Assert.Single(competingReplacements, result => result.Outcome == ElectricityReplacementOutcome.Replaced);
        Assert.Single(competingReplacements, result => result.Outcome == ElectricityReplacementOutcome.Conflict);
        Assert.Equal(2, (await water.InstallationsAsync(community, leaf, token)).Count);

        var streetInstallation = installed.Single(point => point.Id == street).InstallationId;
        var streetReplacement = leafReplacement with
        {
            RequestId = Guid.NewGuid(), InstallationId = streetInstallation, Designation = "Street replacement"
        };
        var competingReplacement = water.ReplaceAsync(community, streetReplacement, today, Actor(), token);
        var competingReading = water.RecognizeAsync(community, streetInstallation, streetReplacement.EffectiveOn,
            2m, today, Actor(), token);
        await Task.WhenAll(competingReplacement, competingReading);
        Assert.Contains(((await competingReplacement).Outcome, (await competingReading).Outcome), new[]
        {
            (ElectricityReplacementOutcome.Replaced, ReadingOutcome.OutsideInstallation),
            (ElectricityReplacementOutcome.ExistingReading, ReadingOutcome.Recognized)
        });
        Assert.Empty((await store.SeriesAsync(community, newDual.Id, token))!.Intervals);
    }

    [Fact]
    public async Task Can_Open_Connection_And_Execute_Trivial_Query()
    {
        var cancellationToken = TestContext.Current.CancellationToken;

        await using var connection = new NpgsqlConnection(_postgres.GetConnectionString());
        await connection.OpenAsync(cancellationToken);

        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1";
        var result = await command.ExecuteScalarAsync(cancellationToken);

        Assert.Equal(1, result);
    }

    [Fact]
    public async Task Manual_Register_Reuses_Owner_And_Rolls_Back_Conflicting_Account()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var source = NpgsqlDataSource.Create(_postgres.GetConnectionString());
        var migration = await File.ReadAllTextAsync(
            Path.Combine(AppContext.BaseDirectory, "001_manual_register.sql"), cancellationToken);
        await using var setup = source.CreateCommand(migration);
        await setup.ExecuteNonQueryAsync(cancellationToken);

        var register = new ManualRegister(new PostgresRegisterStore(source));
        var community = Guid.CreateVersion7();
        var otherCommunity = Guid.CreateVersion7();
        var owner = await register.CreateAsync(community, null, "Pilot owner", "1", "A-1", cancellationToken);
        Assert.Equal(owner, await register.CreateAsync(community, owner, null, "2", "A-2", cancellationToken));

        var conflict = await Assert.ThrowsAsync<PostgresException>(
            () => register.CreateAsync(community, null, "Rolled back", "3", "A-2", cancellationToken));
        Assert.Equal(PostgresErrorCodes.UniqueViolation, conflict.SqlState);
        var foreignOwner = await Assert.ThrowsAsync<PostgresException>(
            () => register.CreateAsync(otherCommunity, owner, null, "1", "A-1", cancellationToken));
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, foreignOwner.SqlState);

        var correctionMigration = await File.ReadAllTextAsync(
            Path.Combine(AppContext.BaseDirectory, "002_ownership_correction.sql"), cancellationToken);
        await using var upgrade = source.CreateCommand(correctionMigration);
        await upgrade.ExecuteNonQueryAsync(cancellationToken);

        var entries = await register.ListAsync(community, cancellationToken);
        Assert.Collection(entries,
            first => Assert.Equal((owner, "1", "A-1"), (first.OwnerId, first.PlotNumber, first.AccountNumber)),
            second => Assert.Equal((owner, "2", "A-2"), (second.OwnerId, second.PlotNumber, second.AccountNumber)));
        Assert.Empty(await register.ListAsync(otherCommunity, cancellationToken));
        await using var count = source.CreateCommand("SELECT count(*) FROM community_register.subject");
        Assert.Equal(1L, await count.ExecuteScalarAsync(cancellationToken));

        var plot = entries[0];
        var revision = Assert.IsType<Guid>(plot.OwnershipRevision);
        var correctOwner = await register.CreateAsync(community, null, "Correct owner", "3", "A-3", cancellationToken);
        var foreignSubject = await register.CreateAsync(otherCommunity, null, "Foreign owner", "1", "A-1", cancellationToken);
        var wrongCommunity = await Assert.ThrowsAsync<PostgresException>(() => register.CorrectOwnerAsync(
            community, plot.PlotId, revision, foreignSubject, "Test", cancellationToken));
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, wrongCommunity.SqlState);

        Assert.True(await register.CorrectOwnerAsync(community, plot.PlotId, revision,
            correctOwner, "Incorrect initial entry", cancellationToken));
        Assert.False(await register.CorrectOwnerAsync(community, plot.PlotId, revision,
            owner, "Stale command", cancellationToken));

        var corrected = (await register.ListAsync(community, cancellationToken))[0];
        Assert.Equal(correctOwner, corrected.OwnerId);
        Assert.Equal(plot.AccountNumber, corrected.AccountNumber);
        Assert.NotEqual(plot.OwnershipRevision, corrected.OwnershipRevision);
        await using var history = source.CreateCommand("""
            SELECT previous_subject_id, corrected_subject_id, reason
            FROM community_register.ownership_correction
            """);
        await using var reader = await history.ExecuteReaderAsync(cancellationToken);
        Assert.True(await reader.ReadAsync(cancellationToken));
        Assert.Equal((owner, correctOwner, "Incorrect initial entry"),
            (reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2)));
        Assert.False(await reader.ReadAsync(cancellationToken));
    }


    [Fact]
    public async Task Manual_Register_Persists_Unknown_Owner_With_Operator_And_Scoped_Account()
    {
        var token = TestContext.Current.CancellationToken;
        await using var source = NpgsqlDataSource.Create(_postgres.GetConnectionString());
        foreach (var file in new[] { "001_manual_register.sql", "002_ownership_correction.sql",
            "003_register_import.sql", "004_register_community_scope.sql", "005_manual_addition.sql" })
        {
            var sql = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, file), token);
            await using var migration = source.CreateCommand(sql);
            await migration.ExecuteNonQueryAsync(token);
        }

        await using var permissions = source.CreateCommand("""
            CREATE ROLE registration_runtime NOSUPERUSER NOBYPASSRLS;
            GRANT USAGE ON SCHEMA community_register TO registration_runtime;
            GRANT SELECT, INSERT ON ALL TABLES IN SCHEMA community_register TO registration_runtime;
            GRANT UPDATE (subject_id, revision) ON community_register.ownership TO registration_runtime;
            """);
        await permissions.ExecuteNonQueryAsync(token);
        await using var runtime = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(_postgres.GetConnectionString())
        {
            Options = "-c role=registration_runtime",
            MaxPoolSize = 1,
            NoResetOnClose = true,
        }.ConnectionString);
        var register = new ManualRegister(new PostgresRegisterStore(runtime));
        var community = Guid.CreateVersion7();
        var addition = new RegisterAddition(Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), "Test");

        await Assert.ThrowsAsync<ArgumentNullException>(() => register.CreateAsync(community, null, null, "1", "01", token));
        await Assert.ThrowsAsync<ArgumentException>(() => register.CreateEntryAsync(
            community, null, "Contradiction", "1", "01", token, addition, ownerUnknown: true));
        var created = await register.CreateEntryAsync(community, null, null, "1", "01", token, addition, ownerUnknown: true);
        Assert.NotEqual(created.PlotId, created.AccountId);
        Assert.Equal(PostgresErrorCodes.UniqueViolation, (await Assert.ThrowsAsync<PostgresException>(() =>
            register.CreateEntryAsync(community, null, null, "2", "01", token,
                addition with { AdmissionId = Guid.CreateVersion7() }, ownerUnknown: true))).SqlState);

        var row = Assert.Single(await register.ListAsync(community, token));
        Assert.Equal((created.PlotId, created.AccountId), (row.PlotId, row.AccountId));
        Assert.Null(row.OwnerId);
        Assert.Null(row.OwnerName);
        Assert.Null(row.OwnershipRevision);
        Assert.Empty(await register.ListAsync(Guid.CreateVersion7(), token));
        await using var unscoped = runtime.CreateCommand("SELECT count(*) FROM community_register.plot");
        Assert.Equal(0L, await unscoped.ExecuteScalarAsync(token));
        await using var persisted = source.CreateCommand("""
            SELECT m.admission_id, m.account_id, m.subject_id, m.basis,
                (SELECT count(*) FROM community_register.subject),
                (SELECT count(*) FROM community_register.ownership)
            FROM community_register.manual_addition m
            JOIN community_register.personal_account a USING (community_id, plot_id)
            WHERE a.id = $1;
            """);
        persisted.Parameters.AddWithValue(created.AccountId);
        await using var reader = await persisted.ExecuteReaderAsync(token);
        Assert.True(await reader.ReadAsync(token));
        Assert.Equal((addition.AdmissionId, addition.AccountId, addition.SubjectId, addition.Basis, 0L, 0L),
            (reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetString(3), reader.GetInt64(4), reader.GetInt64(5)));
        Assert.False(await reader.ReadAsync(token));
    }

    [Fact]
    public async Task Confirmed_Import_Is_Atomic_And_Replay_Safe()
    {
        var token = TestContext.Current.CancellationToken;
        await using var source = NpgsqlDataSource.Create(_postgres.GetConnectionString());
        foreach (var file in new[] { "001_manual_register.sql", "002_ownership_correction.sql", "003_register_import.sql", "004_register_community_scope.sql" })
        {
            var sql = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, file), token);
            await using var migration = source.CreateCommand(sql);
            await migration.ExecuteNonQueryAsync(token);
        }

        await using var permissions = source.CreateCommand("""
            CREATE ROLE register_test_runtime NOSUPERUSER NOBYPASSRLS;
            GRANT USAGE ON SCHEMA community_register TO register_test_runtime;
            GRANT SELECT, INSERT ON ALL TABLES IN SCHEMA community_register TO register_test_runtime;
            GRANT UPDATE (subject_id, revision) ON community_register.ownership TO register_test_runtime;
            """);
        await permissions.ExecuteNonQueryAsync(token);

        var runtimeConnection = new NpgsqlConnectionStringBuilder(_postgres.GetConnectionString())
        {
            Options = "-c role=register_test_runtime",
            MaxPoolSize = 1,
            NoResetOnClose = true,
        };
        await using var runtime = NpgsqlDataSource.Create(runtimeConnection.ConnectionString);
        await using var concurrentRuntime = NpgsqlDataSource.Create(runtimeConnection.ConnectionString);
        var store = new PostgresRegisterStore(runtime);
        var concurrentStore = new PostgresRegisterStore(concurrentRuntime);
        var community = Guid.CreateVersion7();
        var plan = RegisterImportPlan.Create(community,
            [new(2, "1", "S-1", "Pilot owner", "0001"), new(3, "2", "S-1", "Pilot owner", "0002")]);
        Assert.True(plan.Preview([]).CanProceed);
        var results = await Task.WhenAll(store.ApplyImportAsync(plan, "operator", token),
            concurrentStore.ApplyImportAsync(plan, "operator", token));
        Assert.Contains(RegisterImportResult.Applied, results);
        Assert.Contains(RegisterImportResult.AlreadyApplied, results);
        var entries = await store.ListAsync(community, token);
        Assert.Equal(2, entries.Count);
        Assert.Equal(entries[0].OwnerId, entries[1].OwnerId);
        Assert.Equal("0001", entries[0].AccountNumber);

        var receipt = Assert.IsType<RegisterImportReceipt>(
            await store.FindImportReceiptAsync(community, plan.Id, token));
        Assert.Equal("operator", receipt.ConfirmedBy);
        Assert.Equal(DateTimeKind.Utc, receipt.RecordedAtUtc.Kind);
        Assert.Collection(receipt.Items,
            item => Assert.Equal((2, entries[0].PlotId, entries[0].OwnerId, "0001"),
                (item.SourceRow, item.PlotId, item.ImportedSubjectId, item.AccountNumber)),
            item => Assert.Equal((3, entries[1].PlotId, entries[1].OwnerId, "0002"),
                (item.SourceRow, item.PlotId, item.ImportedSubjectId, item.AccountNumber)));
        Assert.NotEqual(receipt.Items[0].AccountId, receipt.Items[1].AccountId);
        Assert.Null(await store.FindImportReceiptAsync(Guid.CreateVersion7(), plan.Id, token));

        var conflicting = RegisterImportPlan.Create(community,
            [new(2, "3", "S-2", "Other", "0003"), new(3, "4", "S-2", "Other", "0002")]);
        Assert.True(conflicting.Preview([]).CanProceed);
        Assert.Equal(RegisterImportResult.Conflicts, await store.ApplyImportAsync(conflicting, "operator", token));
        Assert.Equal(2, (await store.ListAsync(community, token)).Count);
        Assert.Null(await store.FindImportReceiptAsync(community, conflicting.Id, token));
        await using var count = source.CreateCommand("SELECT count(*) FROM community_register.register_import_item");
        Assert.Equal(2L, await count.ExecuteScalarAsync(token));

        await using var connection = await runtime.OpenConnectionAsync(token);
        await using var role = new NpgsqlCommand("SELECT current_user", connection);
        Assert.Equal("register_test_runtime", await role.ExecuteScalarAsync(token));
        await using var unscoped = new NpgsqlCommand("SELECT count(*) FROM community_register.register_import_item", connection);
        Assert.Equal(0L, await unscoped.ExecuteScalarAsync(token));
        await using var transaction = await connection.BeginTransactionAsync(token);
        await using var scope = new NpgsqlCommand(
            "SELECT set_config('community_os.community_id', @scope, true);", connection, transaction);
        scope.Parameters.AddWithValue("scope", Guid.CreateVersion7().ToString("D"));
        await scope.ExecuteNonQueryAsync(token);
        Assert.Equal(0L, await unscoped.ExecuteScalarAsync(token));

        await using var wrongCommunity = new NpgsqlCommand("""
            INSERT INTO community_register.subject (community_id, id, display_name)
            VALUES (@community, uuidv7(), 'Cross-scope attempt');
            """, connection, transaction);
        wrongCommunity.Parameters.AddWithValue("community", community);
        var rejected = await Assert.ThrowsAsync<PostgresException>(() => wrongCommunity.ExecuteNonQueryAsync(token));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, rejected.SqlState);
        await transaction.RollbackAsync(token);
        Assert.Equal(0L, await unscoped.ExecuteScalarAsync(token));
    }

    [Fact]
    public async Task Community_Reservation_Replays_Only_The_Same_Creator_And_Request()
    {
        var token = TestContext.Current.CancellationToken;
        await using var source = NpgsqlDataSource.Create(_postgres.GetConnectionString());
        var sql = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "001_community_reservation.sql"), token);
        await using var migration = source.CreateCommand(sql);
        await migration.ExecuteNonQueryAsync(token);
        var provisioning = new CommunityProvisioning(new PostgresCommunityReservationStore(source));
        var creator = Guid.CreateVersion7();
        var administrator = Guid.CreateVersion7();
        var request = Guid.CreateVersion7();

        var results = await Task.WhenAll(
            provisioning.ReserveAsync(creator, request, administrator, "Test community", token),
            provisioning.ReserveAsync(creator, request, administrator, "Test community", token));
        var first = Assert.IsType<CommunityReservation>(results[0]);
        Assert.Equal(first, results[1]);
        Assert.NotEqual(Guid.Empty, first.CommunityId);
        Assert.NotEqual(Guid.Empty, first.OperationId);

        Assert.Null(await provisioning.ReserveAsync(creator, request, Guid.CreateVersion7(), "Test community", token));
        Assert.Null(await provisioning.ReserveAsync(creator, request, administrator, "Different community", token));
        var separate = Assert.IsType<CommunityReservation>(
            await provisioning.ReserveAsync(Guid.CreateVersion7(), request, administrator, "Test community", token));
        Assert.NotEqual(first.CommunityId, separate.CommunityId);

        await using var count = source.CreateCommand("SELECT count(*) FROM platform_provisioning.community_reservation");
        Assert.Equal(2L, await count.ExecuteScalarAsync(token));
    }

    [Fact]
    public async Task Bootstrap_Administrator_Resumes_Without_Reinstating_A_Revoked_Assignment()
    {
        var token = TestContext.Current.CancellationToken;
        await using var source = NpgsqlDataSource.Create(_postgres.GetConnectionString());
        foreach (var file in new[] { "001_community_reservation.sql", "002_bootstrap_administrator.sql", "003_bootstrap_security_event.sql" })
        {
            var sql = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, file), token);
            await using var migration = source.CreateCommand(sql);
            await migration.ExecuteNonQueryAsync(token);
        }

        var provisioning = new CommunityProvisioning(new PostgresCommunityReservationStore(source));
        var administrator = Guid.CreateVersion7();
        var reservation = Assert.IsType<CommunityReservation>(await provisioning.ReserveAsync(
            Guid.CreateVersion7(), Guid.CreateVersion7(), administrator, "Test community", token));
        var bootstrap = new BootstrapAdministrator(new PostgresBootstrapAdministratorStore(source));
        Assert.Null(await bootstrap.AssignAsync(Guid.CreateVersion7(), token));
        var attempts = await Task.WhenAll(bootstrap.AssignAsync(reservation.OperationId, token),
            bootstrap.AssignAsync(reservation.OperationId, token));
        var granted = Assert.IsType<BootstrapAdministratorAssignment>(attempts[0]);
        Assert.Equal(granted, attempts[1]);
        Assert.Equal(reservation.CommunityId, granted.CommunityId);
        Assert.Equal(administrator, granted.AdministratorAccountId);
        Assert.Null(granted.RevokedAtUtc);

        var revoker = Guid.CreateVersion7();
        Assert.False(await bootstrap.RevokeAsync(Guid.CreateVersion7(), reservation.OperationId, revoker, token));
        Assert.True(await bootstrap.RevokeAsync(reservation.CommunityId, reservation.OperationId, revoker, token));
        Assert.False(await bootstrap.RevokeAsync(reservation.CommunityId, reservation.OperationId, Guid.CreateVersion7(), token));
        var replay = Assert.IsType<BootstrapAdministratorAssignment>(
            await bootstrap.AssignAsync(reservation.OperationId, token));
        Assert.Equal(granted.GrantedAtUtc, replay.GrantedAtUtc);
        Assert.NotNull(replay.RevokedAtUtc);
        await using var revokedBy = source.CreateCommand(
            "SELECT revoked_by_account_id FROM platform_provisioning.bootstrap_administrator");
        Assert.Equal(revoker, await revokedBy.ExecuteScalarAsync(token));
        await using var audit = source.CreateCommand("""
            SELECT event_kind, operation_id, community_id, administrator_account_id, initiating_account_id, recorded_at
            FROM platform_provisioning.bootstrap_security_event
            ORDER BY event_kind;
            """);
        await using var reader = await audit.ExecuteReaderAsync(token);
        Assert.True(await reader.ReadAsync(token));
        Assert.Equal("granted", reader.GetString(0));
        Assert.Equal(reservation.OperationId, reader.GetGuid(1));
        Assert.Equal(reservation.CommunityId, reader.GetGuid(2));
        Assert.Equal(administrator, reader.GetGuid(3));
        Assert.Equal(reservation.CreatorAccountId, reader.GetGuid(4));
        Assert.Equal(granted.GrantedAtUtc, reader.GetDateTime(5));
        Assert.True(await reader.ReadAsync(token));
        Assert.Equal("revoked", reader.GetString(0));
        Assert.Equal(reservation.OperationId, reader.GetGuid(1));
        Assert.Equal(reservation.CommunityId, reader.GetGuid(2));
        Assert.Equal(administrator, reader.GetGuid(3));
        Assert.Equal(revoker, reader.GetGuid(4));
        Assert.Equal(replay.RevokedAtUtc, reader.GetDateTime(5));
        Assert.False(await reader.ReadAsync(token));
    }

    [Fact]
    public async Task Approved_Import_Rejects_Stale_Revision_And_Applies_Once()
    {
        var token = TestContext.Current.CancellationToken;
        await using var source = NpgsqlDataSource.Create(_postgres.GetConnectionString());
        foreach (var file in new[] { "001_manual_register.sql", "002_ownership_correction.sql",
                     "003_register_import.sql", "004_register_community_scope.sql",
                     "006_register_import_draft.sql", "007_register_import_approval.sql",
                     "008_ownership_correction_attribution.sql" })
        {
            var sql = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, file), token);
            await using var migration = source.CreateCommand(sql);
            await migration.ExecuteNonQueryAsync(token);
        }

        var drafts = new PostgresImportDraftStore(source);
        var approvals = new PostgresImportApprovalStore(source);
        var owner = new ImportDraftOwner(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        RegisterImportRow[] rows = [new(2, "01", "", "Source owner", "001", true),
            new(3, "02", "", "Source owner", "002", true)];
        RegisterOwnerDecision[] decisions = [new(2, "explicit", "Verified"), new(3, "explicit", "Verified")];
        var plan = RegisterImportPlan.Create(owner.Community, RegisterImportDraft.Resolve(rows, decisions), rows);
        var draftId = await drafts.CreateAsync(owner, new byte[32], rows, token);
        Assert.True(await drafts.SaveAsync(owner, draftId, 1, decisions, token));
        var key = new ImportSubmissionKey(draftId, 2, plan.Id);
        var preparer = new ImportApprovalActor(owner.Account, owner.Subject, Guid.NewGuid(), null);
        var approver = new ImportApprovalActor(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "synthetic-test");
        Assert.True(await approvals.SubmitAsync(owner.Community, key, preparer, token));
        Assert.True(await drafts.SaveAsync(owner, draftId, 2, decisions, token));
        Assert.Equal(ImportApprovalResult.Stale, await approvals.ApplyAsync(owner.Community, key, approver, token));
        Assert.Null(await approvals.ReceiptAsync(owner.Community, key, token));

        key = key with { Revision = 3 };
        Assert.True(await approvals.SubmitAsync(owner.Community, key, preparer with { AdmissionId = Guid.NewGuid() }, token));
        var results = await Task.WhenAll(
            approvals.ApplyAsync(owner.Community, key, approver with { AdmissionId = Guid.NewGuid() }, token),
            approvals.ApplyAsync(owner.Community, key, approver with { AdmissionId = Guid.NewGuid() }, token));
        Assert.Contains(ImportApprovalResult.Applied, results);
        Assert.Contains(ImportApprovalResult.Replayed, results);
        var receipt = Assert.IsType<RegisterImportReceipt>(await approvals.ReceiptAsync(owner.Community, key, token));
        Assert.Equal(approver.AccountId.ToString(), receipt.ConfirmedBy);
        Assert.Equal(new[] { "001", "002" }, receipt.Items.Select(item => item.AccountNumber));
        Assert.Single(receipt.Items.Select(item => item.ImportedSubjectId).Distinct());
        Assert.Null(await approvals.ReceiptAsync(Guid.NewGuid(), key, token));

        var register = new ManualRegister(new PostgresRegisterStore(source));
        var correctionStore = new PostgresOwnershipCorrectionStore(source);
        var correctedPlot = receipt.Items[0].PlotId;
        var imported = Assert.Single(await register.ListAsync(owner.Community, token), entry => entry.PlotId == correctedPlot);
        var newOwner = await register.CreateAsync(owner.Community, null, "Other owner", "03", "003", token);
        var foreignOwner = await register.CreateAsync(Guid.NewGuid(), null, "Foreign owner", "01", "001", token);
        var correction = new OwnershipCorrection(correctedPlot, Assert.IsType<Guid>(imported.OwnershipRevision),
            newOwner, "Wrong initial link");
        var corrector = new OwnershipCorrectionActor(Guid.NewGuid(), owner.Account, owner.Subject, "synthetic-correction");
        Assert.Equal(OwnershipCorrectionResult.InvalidOwner, await correctionStore.CorrectAsync(owner.Community,
            correction with { OwnerId = foreignOwner }, corrector, token));
        Assert.Equal(OwnershipCorrectionResult.Unchanged, await correctionStore.CorrectAsync(owner.Community,
            correction with { OwnerId = Assert.IsType<Guid>(imported.OwnerId) },
            corrector with { AdmissionId = Guid.NewGuid() }, token));
        var corrections = await Task.WhenAll(
            correctionStore.CorrectAsync(owner.Community, correction, corrector with { AdmissionId = Guid.NewGuid() }, token),
            correctionStore.CorrectAsync(owner.Community, correction, corrector with { AdmissionId = Guid.NewGuid() }, token));
        Assert.Contains(OwnershipCorrectionResult.Corrected, corrections);
        Assert.Contains(OwnershipCorrectionResult.Stale, corrections);
        var history = Assert.Single(await correctionStore.HistoryAsync(owner.Community, correctedPlot, token));
        Assert.Equal((imported.OwnerId, newOwner, correction.Reason), (history.PreviousOwnerId, history.CorrectedOwnerId, history.Reason));
        Assert.Equal(corrector.AccountId, history.AccountId);
        Assert.Equal(corrector.SubjectId, history.SubjectId);
        Assert.Empty(await correctionStore.HistoryAsync(Guid.NewGuid(), correctedPlot, token));
        var corrected = Assert.Single(await register.ListAsync(owner.Community, token), entry => entry.PlotId == correctedPlot);
        Assert.Equal(newOwner, corrected.OwnerId);
        Assert.Equal(imported.AccountNumber, corrected.AccountNumber);
        var after = Assert.IsType<RegisterImportReceipt>(await approvals.ReceiptAsync(owner.Community, key, token));
        Assert.Equal(receipt.Items, after.Items);
    }

    [Fact]
    public async Task Import_Draft_Is_Private_To_Community_Account_And_Subject_And_Requires_Current_Revision()
    {
        var token = TestContext.Current.CancellationToken;
        await using var source = NpgsqlDataSource.Create(_postgres.GetConnectionString());
        await using var schema = source.CreateCommand("CREATE SCHEMA community_register;");
        await schema.ExecuteNonQueryAsync(token);
        await using var migration = source.CreateCommand(await File.ReadAllTextAsync(
            Path.Combine(AppContext.BaseDirectory, "006_register_import_draft.sql"), token));
        await migration.ExecuteNonQueryAsync(token);

        var store = new PostgresImportDraftStore(source);
        var owner = new ImportDraftOwner(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var id = await store.CreateAsync(owner, new byte[32],
            [new(7, "0001", "", "Source owner", "00009", true)], token);
        RegisterOwnerDecision[] decisions = [new(7, "explicit-owner", "Confirmed owner")];
        Assert.True(await store.SaveAsync(owner, id, 1, decisions, token));
        Assert.False(await store.SaveAsync(owner, id, 1, [], token));
        var draft = Assert.IsType<ImportDraft>(await store.ReadAsync(owner, id, token));
        Assert.Equal(2, draft.Revision);
        Assert.Equal("00009", Assert.Single(draft.Source).AccountNumber);
        Assert.Equal(decisions[0], Assert.Single(draft.Decisions));
        Assert.Equal(id, Assert.Single(await store.ListAsync(owner, token)).Id);

        foreach (var outsider in new[] { owner with { Community = Guid.NewGuid() },
                     owner with { Account = Guid.NewGuid() }, owner with { Subject = Guid.NewGuid() } })
        {
            Assert.Empty(await store.ListAsync(outsider, token));
            Assert.Null(await store.ReadAsync(outsider, id, token));
            Assert.False(await store.SaveAsync(outsider, id, 2, [], token));
        }
    }

    [Fact]
    public async Task Register_Admission_Is_Durable_Before_Execution_And_Revocation_Blocks_New_Writes()
    {
        var token = TestContext.Current.CancellationToken;
        await using var source = NpgsqlDataSource.Create(_postgres.GetConnectionString());
        foreach (var file in new[] { "001_community_reservation.sql", "005_platform_authentication.sql",
                     "009_register_access.sql", "010_register_import_preparation.sql", "011_register_import_approval.sql",
                     "012_ownership_correction_access.sql", "013_electricity_access.sql", "014_electricity_replacement_access.sql",
                     "015_electricity_register_admission.sql", "016_common_electricity_access.sql",
                     "017_electricity_topology_access.sql", "018_water_access.sql", "019_billing_access.sql",
                     "020_recalculation_access.sql", "021_one_off_access.sql", "022_payment_access.sql",
                     "023_cash_acceptance_access.sql", "024_bank_statement_access.sql", "025_reallocation_access.sql",
                     "026_payment_correction_access.sql", "027_overpayment_access.sql", "028_member_fee_advance_access.sql",
                     "029_water_topology_admission.sql", "030_water_replacement_access.sql", "031_water_verification_access.sql",
                     "032_budget_access.sql", "033_expense_access.sql", "034_expense_allocation_access.sql" })
        {
            var sql = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, file), token);
            await using var migration = source.CreateCommand(sql);
            await migration.ExecuteNonQueryAsync(token);
        }

        var accounts = new PlatformAuthenticationStore(source);
        var actor = await accounts.AddAccountAsync("register-operator", Guid.NewGuid().ToString("N"), false, token);
        var credential = Assert.IsType<PlatformCredential>(await accounts.FindCredentialAsync("register-operator", token));
        var session = Assert.IsType<string>(await accounts.StartSessionAsync(credential, token));
        var community = Guid.NewGuid();
        var subject = Guid.NewGuid();
        await using var seed = source.CreateCommand("""
            INSERT INTO platform_provisioning.community_reservation
                (operation_id, community_id, creator_account_id, request_id, initial_administrator_account_id, display_name)
                VALUES (gen_random_uuid(), @community, @actor, gen_random_uuid(), @actor, 'Test');
            INSERT INTO platform_provisioning.register_availability (community_id, community_active, register_enabled)
                VALUES (@community, true, true);
            INSERT INTO platform_provisioning.register_operator
                (community_id, account_id, subject_id, linked, can_read, can_add, addition_basis)
                VALUES (@community, @actor, @subject, true, true, true, 'synthetic');
            """);
        seed.Parameters.AddWithValue("community", community);
        seed.Parameters.AddWithValue("actor", actor);
        seed.Parameters.AddWithValue("subject", subject);
        await seed.ExecuteNonQueryAsync(token);
        var access = new RegisterAccessStore(source);

        Assert.True(await access.WithAccessAsync(session, community, true, async admitted =>
        {
            Assert.Equal((actor, subject, "synthetic"), (admitted.AccountId, admitted.SubjectId, admitted.AdditionBasis));
            await using var committed = source.CreateCommand("""
                SELECT count(*) FROM platform_provisioning.register_addition_admission WHERE id = @id;
                """);
            committed.Parameters.AddWithValue("id", admitted.AdmissionId);
            Assert.Equal(1L, await committed.ExecuteScalarAsync(token));
            await using var revoke = source.CreateCommand("""
                UPDATE platform_provisioning.register_operator SET can_add = false;
                """);
            Assert.Equal(1, await revoke.ExecuteNonQueryAsync(token));
            return true;
        }, false, token));

        Assert.False(await access.WithAccessAsync(session, community, true, _ => Task.FromResult(true), false, token));
        Assert.True(await access.WithAccessAsync(session, community, false, _ => Task.FromResult(true), false, token));
        Assert.False(await access.WithAccessAsync(session, Guid.NewGuid(), false, _ => Task.FromResult(true), false, token));

        var topologyDate = new DateOnly(2026, 1, 1);
        Task<bool> TryPublishTopology(Guid id) => access.WithAccessAsync(session, id, RegisterPermission.PublishElectricityTopology,
            async admitted =>
            {
                await using var committed = source.CreateCommand("""
                    SELECT count(*) FROM platform_provisioning.electricity_admission
                    WHERE id = @id AND action = 'publish-topology';
                    """);
                committed.Parameters.AddWithValue("id", admitted.AdmissionId);
                return admitted.AdditionBasis == "synthetic topology" && await committed.ExecuteScalarAsync(token) is 1L;
            }, false, token, electricity: new(id, topologyDate));
        await using var topologyGrant = source.CreateCommand("""
            UPDATE platform_provisioning.register_availability SET electricity_enabled = true;
            UPDATE platform_provisioning.register_operator SET can_read_electricity = true;
            """);
        await topologyGrant.ExecuteNonQueryAsync(token);
        Assert.False(await TryPublishTopology(community));

        Task<bool> TryRecognizeWater(Guid id) => access.WithAccessAsync(session, id, RegisterPermission.RecognizeWater,
            async admitted =>
            {
                await using var committed = source.CreateCommand("""
                    SELECT count(*) FROM platform_provisioning.water_admission WHERE id = @id AND action = 'recognize';
                    """);
                committed.Parameters.AddWithValue("id", admitted.AdmissionId);
                return admitted.AdditionBasis == "synthetic water" && await committed.ExecuteScalarAsync(token) is 1L;
            }, false, token, water: new(Guid.NewGuid(), topologyDate));
        Assert.False(await TryRecognizeWater(community));

        var billingTarget = new BillingTarget(topologyDate, topologyDate.AddMonths(1), new string('A', 64));
        Task<bool> TryPostBilling(Guid id) => access.WithAccessAsync(session, id, RegisterPermission.PostBilling,
            async admitted =>
            {
                await using var committed = source.CreateCommand("""
                    SELECT count(*) FROM platform_provisioning.billing_admission WHERE id = @id AND digest = @digest;
                    """);
                committed.Parameters.AddWithValue("id", admitted.AdmissionId);
                committed.Parameters.AddWithValue("digest", billingTarget.Digest);
                return admitted.AdditionBasis == "synthetic billing" && await committed.ExecuteScalarAsync(token) is 1L;
            }, false, token, billing: billingTarget);
        Assert.False(await TryPostBilling(community));
        Task<bool> TryRecalculate() => access.WithAccessAsync(session, community, RegisterPermission.RecalculateBilling,
            _ => Task.FromResult(true), false, token, recalculation: new(Guid.NewGuid(), billingTarget.Digest));
        Assert.False(await TryRecalculate());
        await using var billingGrant = source.CreateCommand("""
            UPDATE platform_provisioning.register_availability SET billing_enabled = true;
            UPDATE platform_provisioning.register_operator SET can_read_billing = true, billing_post_basis = 'synthetic billing';
            """);
        await billingGrant.ExecuteNonQueryAsync(token);
        Assert.True(await TryPostBilling(community));
        var paymentTarget = new PaymentTarget(Guid.NewGuid(), billingTarget.Digest);
        Task<bool> TryPayment(RegisterPermission permission, Guid id) => access.WithAccessAsync(session, id, permission,
            _ => Task.FromResult(true), false, token, payment: paymentTarget);
        await using var paymentGrant = source.CreateCommand("""
            UPDATE platform_provisioning.register_operator SET payment_record_basis = 'synthetic receipt';
            """);
        await paymentGrant.ExecuteNonQueryAsync(token);
        Assert.True(await TryPayment(RegisterPermission.RecordPayment, community));
        Assert.False(await TryPayment(RegisterPermission.AllocatePayment, community));
        Assert.False(await TryPayment(RegisterPermission.ReallocatePayment, community));
        Assert.False(await TryPayment(RegisterPermission.CorrectPayment, community));
        await using var grantCorrection = source.CreateCommand("""
            UPDATE platform_provisioning.register_operator SET payment_correct_basis = 'Synthetic payment correction';
            """);
        await grantCorrection.ExecuteNonQueryAsync(token);
        Assert.True(await TryPayment(RegisterPermission.CorrectPayment, community));
        Assert.False(await TryPayment(RegisterPermission.CorrectPayment, Guid.NewGuid()));
        await using var revokeCorrection = source.CreateCommand("""
            UPDATE platform_provisioning.register_operator SET payment_correct_basis = NULL;
            """);
        await revokeCorrection.ExecuteNonQueryAsync(token);
        Assert.False(await TryPayment(RegisterPermission.CorrectPayment, community));
        await using var grantTransfer = source.CreateCommand("""
            UPDATE platform_provisioning.register_operator SET payment_reallocate_basis = 'Synthetic transfer';
            """);
        await grantTransfer.ExecuteNonQueryAsync(token);
        Assert.True(await TryPayment(RegisterPermission.ReallocatePayment, community));
        Assert.False(await TryPayment(RegisterPermission.ReallocatePayment, Guid.NewGuid()));
        await using var revokeTransfer = source.CreateCommand("""
            UPDATE platform_provisioning.register_operator SET payment_reallocate_basis = NULL;
            """);
        await revokeTransfer.ExecuteNonQueryAsync(token);
        Assert.False(await TryPayment(RegisterPermission.ReallocatePayment, community));
        Assert.False(await TryPayment(RegisterPermission.AcceptCash, community));
        await using var grantCash = source.CreateCommand("""
            UPDATE platform_provisioning.register_operator SET cash_acceptance_basis = 'synthetic cashier';
            """);
        await grantCash.ExecuteNonQueryAsync(token);
        Assert.True(await TryPayment(RegisterPermission.AcceptCash, community));
        Assert.False(await TryPayment(RegisterPermission.AcceptCash, Guid.NewGuid()));
        Assert.False(await TryPayment(RegisterPermission.AllocatePayment, community));
        await using var revokeCash = source.CreateCommand("""
            UPDATE platform_provisioning.register_operator SET cash_acceptance_basis = NULL;
            """);
        await revokeCash.ExecuteNonQueryAsync(token);
        Assert.False(await TryPayment(RegisterPermission.AcceptCash, community));
        Assert.False(await TryPayment(RegisterPermission.RecordPayment, Guid.NewGuid()));
        await using var allocationGrant = source.CreateCommand("""
            UPDATE platform_provisioning.register_operator
            SET payment_record_basis = NULL, payment_allocate_basis = 'synthetic allocation';
            """);
        await allocationGrant.ExecuteNonQueryAsync(token);
        Assert.False(await TryPayment(RegisterPermission.RecordPayment, community));
        Assert.True(await TryPayment(RegisterPermission.AllocatePayment, community));
        await using var allocationRevoke = source.CreateCommand("""
            UPDATE platform_provisioning.register_operator SET payment_allocate_basis = NULL;
            """);
        await allocationRevoke.ExecuteNonQueryAsync(token);
        Assert.False(await TryPayment(RegisterPermission.AllocatePayment, community));
        Task<bool> TryOneOff(Guid id) => access.WithAccessAsync(session, id, RegisterPermission.PostOneOff,
            _ => Task.FromResult(true), false, token, oneOff: new(Guid.NewGuid(), billingTarget.Digest));
        Assert.False(await TryOneOff(community));
        await using var oneOffGrant = source.CreateCommand("""
            UPDATE platform_provisioning.register_operator SET one_off_post_basis = 'synthetic one-off';
            """);
        await oneOffGrant.ExecuteNonQueryAsync(token);
        Assert.True(await TryOneOff(community));
        Assert.False(await TryOneOff(Guid.NewGuid()));
        await using var oneOffRevoke = source.CreateCommand("""
            UPDATE platform_provisioning.register_operator SET one_off_post_basis = NULL;
            """);
        await oneOffRevoke.ExecuteNonQueryAsync(token);
        Assert.False(await TryOneOff(community));
        await using var recalculateGrant = source.CreateCommand("""
            UPDATE platform_provisioning.register_operator SET billing_recalculate_basis = 'synthetic recalculation';
            """);
        await recalculateGrant.ExecuteNonQueryAsync(token);
        Assert.True(await TryRecalculate());
        await using var recalculateRevoke = source.CreateCommand("""
            UPDATE platform_provisioning.register_operator SET billing_recalculate_basis = NULL;
            """);
        await recalculateRevoke.ExecuteNonQueryAsync(token);
        Assert.False(await TryRecalculate());
        Assert.False(await TryPostBilling(Guid.NewGuid()));
        await using var billingRevocation = source.CreateCommand("""
            UPDATE platform_provisioning.register_operator SET billing_post_basis = NULL;
            """);
        await billingRevocation.ExecuteNonQueryAsync(token);
        Assert.False(await TryPostBilling(community));
        Assert.True(await access.WithAccessAsync(session, community, RegisterPermission.ReadBilling,
            _ => Task.FromResult(true), false, token));
        await using var waterGrant = source.CreateCommand("""
            UPDATE platform_provisioning.register_availability SET water_enabled = true;
            UPDATE platform_provisioning.register_operator
            SET can_read_water = true, water_recognition_basis = 'synthetic water';
            """);
        await waterGrant.ExecuteNonQueryAsync(token);
        Assert.True(await TryRecognizeWater(community));
        var verificationTarget = Guid.NewGuid();
        Task<Guid> TryVerifyWater(Guid id) => access.WithAccessAsync(session, id, RegisterPermission.VerifyWater,
            actor => Task.FromResult(actor.AdmissionId), Guid.Empty, token, water: new(verificationTarget, topologyDate));
        Assert.Equal(Guid.Empty, await TryVerifyWater(community));
        await using var verificationGrant = source.CreateCommand("""
            UPDATE platform_provisioning.register_operator SET water_verification_basis = 'synthetic verification';
            """);
        await verificationGrant.ExecuteNonQueryAsync(token);
        Assert.True(Assert.Single((await access.ListAsync(session, token))!).CanVerifyWater);
        Assert.Equal(Guid.Empty, await TryVerifyWater(Guid.NewGuid()));
        var verificationAdmission = await TryVerifyWater(community);
        Assert.NotEqual(Guid.Empty, verificationAdmission);
        await using var verificationAudit = source.CreateCommand("""
            SELECT count(*) FROM platform_provisioning.water_admission
            WHERE id=@id AND action='verify-meter' AND community_id=@community
              AND target_id=@target AND effective_on=@date AND basis='synthetic verification';
            """);
        verificationAudit.Parameters.AddWithValue("id", verificationAdmission);
        verificationAudit.Parameters.AddWithValue("community", community);
        verificationAudit.Parameters.AddWithValue("target", verificationTarget);
        verificationAudit.Parameters.AddWithValue("date", topologyDate);
        Assert.Equal(1L, await verificationAudit.ExecuteScalarAsync(token));
        await using var verificationRevoke = source.CreateCommand("""
            UPDATE platform_provisioning.register_operator SET water_verification_basis = NULL;
            """);
        await verificationRevoke.ExecuteNonQueryAsync(token);
        Assert.False(Assert.Single((await access.ListAsync(session, token))!).CanVerifyWater);
        Assert.Equal(Guid.Empty, await TryVerifyWater(community));
        Assert.False(await TryRecognizeWater(Guid.NewGuid()));
        Assert.True(Assert.Single((await access.ListAsync(session, token))!).CanReadWater);
        await using var waterRevocation = source.CreateCommand("""
            UPDATE platform_provisioning.register_operator SET water_recognition_basis = NULL;
            """);
        await waterRevocation.ExecuteNonQueryAsync(token);
        Assert.False(await TryRecognizeWater(community));
        await using var publishGrant = source.CreateCommand("""
            UPDATE platform_provisioning.register_operator SET topology_publication_basis = 'synthetic topology';
            """);
        await publishGrant.ExecuteNonQueryAsync(token);
        Assert.True(await TryPublishTopology(community));
        Assert.False(await TryPublishTopology(Guid.NewGuid()));
        await using var publishRevocation = source.CreateCommand("""
            UPDATE platform_provisioning.register_operator SET topology_publication_basis = NULL;
            """);
        await publishRevocation.ExecuteNonQueryAsync(token);
        Assert.False(await TryPublishTopology(community));

        Task<bool> TryPrepare() => access.WithAccessAsync(session, community, RegisterPermission.WriteImportDraft,
            _ => Task.FromResult(true), false, token);
        Assert.False(await TryPrepare());
        await using var grantPreparation = source.CreateCommand("""
            UPDATE platform_provisioning.register_operator SET can_prepare_import = true;
            """);
        await grantPreparation.ExecuteNonQueryAsync(token);
        Assert.True(await TryPrepare());
        await using var revokePreparation = source.CreateCommand("""
            UPDATE platform_provisioning.register_operator SET can_prepare_import = false;
            """);
        await revokePreparation.ExecuteNonQueryAsync(token);
        Assert.False(await TryPrepare());

        await using var grantApproval = source.CreateCommand("""
            UPDATE platform_provisioning.register_operator
            SET can_approve_import = true, import_approval_basis = 'synthetic';
            """);
        await grantApproval.ExecuteNonQueryAsync(token);
        await using var revoker = await source.OpenConnectionAsync(token);
        await using var revocation = await revoker.BeginTransactionAsync(token);
        await using var revokeApproval = new NpgsqlCommand("""
            UPDATE platform_provisioning.register_operator SET can_approve_import = false;
            """, revoker, revocation);
        Assert.Equal(1, await revokeApproval.ExecuteNonQueryAsync(token));

        var settings = new NpgsqlConnectionStringBuilder(_postgres.GetConnectionString())
            { ApplicationName = "i1-concurrent-approval" };
        await using var approvalSource = NpgsqlDataSource.Create(settings.ConnectionString);
        var approval = new RegisterAccessStore(approvalSource).WithAccessAsync(session, community,
            RegisterPermission.ApproveImport, _ => Task.FromResult(true), false, token,
            new(Guid.NewGuid(), 1, new string('A', 64)));
        await using var waiting = source.CreateCommand("""
            SELECT EXISTS (SELECT 1 FROM pg_stat_activity
                WHERE application_name = 'i1-concurrent-approval' AND wait_event_type = 'Lock');
            """);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        while (await waiting.ExecuteScalarAsync(deadline.Token) is not true)
        {
            await Task.Delay(25, deadline.Token);
        }
        await revocation.CommitAsync(token);
        Assert.False(await approval);
        await using var admissions = source.CreateCommand("SELECT count(*) FROM platform_provisioning.register_import_admission;");
        Assert.Equal(0L, await admissions.ExecuteScalarAsync(token));
    }

    [Fact]
    public async Task Platform_Session_Guards_One_Atomic_Bootstrap_With_A_Single_Connection()
    {
        var token = TestContext.Current.CancellationToken;
        var settings = new NpgsqlConnectionStringBuilder(_postgres.GetConnectionString()) { MaxPoolSize = 1 };
        await using var source = NpgsqlDataSource.Create(settings.ConnectionString);
        foreach (var file in new[] { "001_community_reservation.sql", "002_bootstrap_administrator.sql",
                     "003_bootstrap_security_event.sql", "005_platform_authentication.sql" })
        {
            var sql = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, file), token);
            await using var migration = source.CreateCommand(sql);
            await migration.ExecuteNonQueryAsync(token);
        }

        var accounts = new PlatformAuthenticationStore(source);
        var password = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(20));
        var creator = await accounts.AddAccountAsync("creator", password, true, token);
        var administrator = await accounts.AddAccountAsync("administrator", password, false, token);
        var credential = Assert.IsType<PlatformCredential>(await accounts.FindCredentialAsync("CREATOR", token));
        var ordinary = Assert.IsType<PlatformCredential>(await accounts.FindCredentialAsync("administrator", token));
        Assert.StartsWith("argon2id-v19-", credential.PasswordHash);
        Assert.NotEqual(ordinary.PasswordHash, credential.PasswordHash);
        Assert.True(await PlatformPassword.VerifyAsync(password, credential.PasswordHash));
        Assert.False(await PlatformPassword.VerifyAsync(password + "x", credential.PasswordHash));
        var session = Assert.IsType<string>(await accounts.StartSessionAsync(credential, token));
        var ordinarySession = Assert.IsType<string>(await accounts.StartSessionAsync(ordinary, token));
        var request = Guid.CreateVersion7();
        Task<CommunityReservation?> Run(string sessionToken, bool abort = false) =>
            accounts.WithCreatorAsync<CommunityReservation?>(sessionToken, administrator, async (actor, active, tx) =>
            {
                Assert.True(active);
                var provisioning = new CommunityProvisioning(new PostgresCommunityReservationStore(source, tx));
                var reservation = Assert.IsType<CommunityReservation>(
                    await provisioning.ReserveAsync(actor, request, administrator, "Test community", token));
                var bootstrap = new BootstrapAdministrator(new PostgresBootstrapAdministratorStore(source, tx));
                Assert.NotNull(await bootstrap.AssignAsync(reservation.OperationId, token));
                if (abort) throw new InvalidOperationException("Test rollback");
                return reservation;
            }, null, token);

        Assert.Null(await Run(ordinarySession));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(session, abort: true));
        await using var count = source.CreateCommand("SELECT count(*) FROM platform_provisioning.community_reservation");
        Assert.Equal(0L, await count.ExecuteScalarAsync(token));

        var applied = Assert.IsType<CommunityReservation>(await Run(session));
        Assert.Equal(creator, applied.CreatorAccountId);
        Assert.Equal(administrator, await accounts.ResolveAssignedAccountAsync(ordinarySession, applied.CommunityId, token));
        Assert.Null(await accounts.ResolveAssignedAccountAsync(ordinarySession, Guid.CreateVersion7(), token));
        await accounts.RevokeSessionAsync(session, token);
        Assert.Null(await Run(session));

        await using var expire = source.CreateCommand("""
            UPDATE platform_provisioning.platform_session SET expires_at = clock_timestamp()
            WHERE account_id = @account;
            """);
        expire.Parameters.AddWithValue("account", administrator);
        await expire.ExecuteNonQueryAsync(token);
        Assert.Null(await accounts.ResolveAssignedAccountAsync(ordinarySession, applied.CommunityId, token));
    }

    [Fact]
    public async Task Password_Recovery_Consumes_One_Code_And_Revokes_All_Sessions_Atomically()
    {
        var token = TestContext.Current.CancellationToken;
        await using var source = NpgsqlDataSource.Create(_postgres.GetConnectionString());
        foreach (var file in new[] { "001_community_reservation.sql", "005_platform_authentication.sql",
                     "006_password_recovery.sql" })
        {
            var sql = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, file), token);
            await using var migration = source.CreateCommand(sql);
            await migration.ExecuteNonQueryAsync(token);
        }

        var accounts = new PlatformAuthenticationStore(source);
        var recovery = new PlatformPasswordRecovery(source);
        static string RandomPassword() => Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(20));
        var oldPassword = RandomPassword();
        var newPassword = RandomPassword();
        var id = await accounts.AddAccountAsync("creator", oldPassword, true, token);
        await accounts.AddAccountAsync("other", RandomPassword(), false, token);
        var old = Assert.IsType<PlatformCredential>(await accounts.FindCredentialAsync("creator", token));
        var firstSession = Assert.IsType<string>(await accounts.StartSessionAsync(old, token));
        var secondSession = Assert.IsType<string>(await accounts.StartSessionAsync(old, token));
        var firstCode = Assert.IsType<string>(await recovery.IssueAsync(id, token));
        var code = Assert.IsType<string>(await recovery.IssueAsync(id, token));
        Assert.False(await recovery.ConsumeAsync("creator", firstCode, newPassword, token));
        Assert.False(await recovery.ConsumeAsync("other", code, newPassword, token));
        Assert.False(await recovery.ConsumeAsync("creator", code, oldPassword, token));

        await using var rejectAudit = source.CreateCommand("""
            ALTER TABLE platform_provisioning.platform_auth_security_event
            ADD CONSTRAINT test_reject_recovery CHECK (event_kind <> 'recovery-used');
            """);
        await rejectAudit.ExecuteNonQueryAsync(token);
        await Assert.ThrowsAsync<PostgresException>(() => recovery.ConsumeAsync("creator", code, newPassword, token));
        Assert.Equal(old, await accounts.FindCredentialAsync("creator", token));
        Assert.True(await accounts.WithCreatorAsync(firstSession, null, (_, _, _) => Task.FromResult(true), false, token));
        await using var restoreAudit = source.CreateCommand("""
            ALTER TABLE platform_provisioning.platform_auth_security_event DROP CONSTRAINT test_reject_recovery;
            """);
        await restoreAudit.ExecuteNonQueryAsync(token);

        var attempts = await Task.WhenAll(recovery.ConsumeAsync("creator", code, newPassword, token),
            recovery.ConsumeAsync("creator", code, newPassword, token));
        Assert.Single(attempts, result => result);
        Assert.Null(await accounts.StartSessionAsync(old, token));
        foreach (var previous in new[] { firstSession, secondSession })
        {
            Assert.False(await accounts.WithCreatorAsync(previous, null, (_, _, _) => Task.FromResult(true), false, token));
        }

        var current = Assert.IsType<PlatformCredential>(await accounts.FindCredentialAsync("creator", token));
        Assert.False(await PlatformPassword.VerifyAsync(oldPassword, current.PasswordHash));
        Assert.True(await PlatformPassword.VerifyAsync(newPassword, current.PasswordHash));
        var fresh = Assert.IsType<string>(await accounts.StartSessionAsync(current, token));
        Assert.True(await accounts.WithCreatorAsync(fresh, null, (_, _, _) => Task.FromResult(true), false, token));
        await using var audit = source.CreateCommand("""
            SELECT count(*) FROM platform_provisioning.platform_auth_security_event
            WHERE event_kind IN ('recovery-issued', 'recovery-used', 'session-revoked');
            """);
        Assert.Equal(5L, await audit.ExecuteScalarAsync(token));
    }

    [Fact]
    public async Task Recovery_Delivery_Retries_The_Same_Code_And_Revocation_Invalidates_It()
    {
        var token = TestContext.Current.CancellationToken;
        await using var source = NpgsqlDataSource.Create(_postgres.GetConnectionString());
        foreach (var file in new[] { "001_community_reservation.sql", "005_platform_authentication.sql",
                     "006_password_recovery.sql", "007_recovery_delivery.sql", "008_short_recovery_code.sql" })
        {
            var sql = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, file), token);
            await using var migration = source.CreateCommand(sql);
            await migration.ExecuteNonQueryAsync(token);
        }

        var accounts = new PlatformAuthenticationStore(source);
        var password = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24));
        var account = await accounts.AddAccountAsync("mail-user", password, false, token);
        var telegramAccount = await accounts.AddAccountAsync("telegram-user", password, false, token);
        await accounts.AddAccountAsync("no-channel", password, false, token);
        var bindings = new RecoveryChannelOperator(source);
        Assert.True(await bindings.SetAsync(account, "email", "synthetic@example.invalid", token));
        Assert.True(await bindings.SetAsync(telegramAccount, "telegram", "123456", token));
        var store = new RecoveryDeliveryStore(source, System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        var email = new RecordingRecoveryTransport(RecoveryDeliveryOutcome.Retry);
        var telegram = new RecordingRecoveryTransport(RecoveryDeliveryOutcome.Sent);
        var processor = new RecoveryDeliveryProcessor(store, new Dictionary<string, IRecoveryTransport>
        {
            ["email"] = email,
            ["telegram"] = telegram,
        });

        await store.RequestAsync("unknown", token);
        await store.RequestAsync("no-channel", token);
        Assert.False(await processor.ProcessOneAsync(token));
        await Task.WhenAll(store.RequestAsync("mail-user", token), store.RequestAsync("mail-user", token));
        Assert.True(await processor.ProcessOneAsync(token));
        Assert.False(await processor.ProcessOneAsync(token));
        await using var ready = source.CreateCommand("""
            UPDATE platform_provisioning.recovery_delivery SET available_at = clock_timestamp();
            """);
        await ready.ExecuteNonQueryAsync(token);
        Assert.True(await processor.ProcessOneAsync(token));
        Assert.Equal(2, email.Messages.Count);
        Assert.Equal(email.Messages[0], email.Messages[1]);
        Assert.Equal("synthetic@example.invalid", email.Messages[0].Destination);

        await store.RequestAsync("telegram-user", token);
        Assert.True(await processor.ProcessOneAsync(token));
        Assert.Equal("123456", Assert.Single(telegram.Messages).Destination);
        Assert.Matches("^[0-9]{6}$", telegram.Messages[0].Code);
        Assert.Matches("^[0-9]{6}$", email.Messages[0].Code);

        var recovery = new PlatformPasswordRecovery(source, store);
        var newPassword = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24));
        Assert.True(await bindings.SetAsync(account, null, null, token));
        Assert.False(await recovery.ConsumeAsync("mail-user", email.Messages[0].Code, newPassword, token));
        var code = telegram.Messages[0].Code;
        var competing = await Task.WhenAll(recovery.ConsumeAsync("telegram-user", code, newPassword, token),
            recovery.ConsumeAsync("telegram-user", code, newPassword, token));
        Assert.Single(competing, accepted => accepted);
        await store.RequestAsync("telegram-user", token);
        Assert.False(await processor.ProcessOneAsync(token));

        // Exercise the persisted limit without running ten additional Argon2 computations.
        await using var credentials = source.CreateCommand("""
            SELECT password_hash FROM platform_provisioning.platform_account WHERE login = 'mail-user';
            """);
        var hash = Assert.IsType<string>(await credentials.ExecuteScalarAsync(token));
        await using var rebind = source.CreateCommand("""
            UPDATE platform_provisioning.platform_auth_security_event
            SET recorded_at = clock_timestamp() - interval '61 seconds' WHERE event_kind = 'recovery-issued';
            """);
        await rebind.ExecuteNonQueryAsync(token);
        Assert.True(await bindings.SetAsync(account, "email", "synthetic@example.invalid", token));
        await store.RequestAsync("mail-user", token);
        var job = Assert.IsType<RecoveryDeliveryJob>(await store.ClaimAsync(token));
        async Task<bool> TryDigest(byte[] digest, string login = "mail-user")
        {
            await using var command = source.CreateCommand("""
                SELECT platform_provisioning.consume_short_recovery(@login, @issuance, @digest, @hash, @hash);
                """);
            command.Parameters.AddWithValue("login", login);
            command.Parameters.AddWithValue("issuance", job.Id);
            command.Parameters.AddWithValue("digest", digest);
            command.Parameters.AddWithValue("hash", hash);
            return await command.ExecuteScalarAsync(token) is true;
        }

        Assert.False(await TryDigest(job.Digest, "telegram-user"));
        var guesses = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => TryDigest(new byte[32])));
        Assert.All(guesses, accepted => Assert.False(accepted));
        await using var failures = source.CreateCommand("SELECT count(*) FROM platform_provisioning.recovery_short_failure");
        Assert.Equal(5L, await failures.ExecuteScalarAsync(token));
        var restarted = new PlatformPasswordRecovery(source, store);
        Assert.False(await restarted.ConsumeAsync("mail-user", store.DeriveShortCode(job.Id), newPassword, token));

        var manual = Assert.IsType<string>(await restarted.IssueAsync(account, token));
        Assert.Equal(64, manual.Length);
        Assert.True(await restarted.ConsumeAsync("mail-user", manual, newPassword, token));
        await rebind.ExecuteNonQueryAsync(token);
        await store.RequestAsync("mail-user", token);
        var nextJob = Assert.IsType<RecoveryDeliveryJob>(await store.ClaimAsync(token));
        Assert.NotEqual(job.Id, nextJob.Id);
        Assert.False(await restarted.ConsumeAsync("mail-user", store.DeriveShortCode(nextJob.Id), password, token));

        await using var expire = source.CreateCommand("""
            UPDATE platform_provisioning.platform_password_recovery SET expires_at = clock_timestamp()
            WHERE account_id = @account;
            UPDATE platform_provisioning.recovery_short_failure SET attempted_at = clock_timestamp() - interval '16 minutes'
            WHERE account_id = @account;
            """);
        expire.Parameters.AddWithValue("account", account);
        await expire.ExecuteNonQueryAsync(token);
        Assert.False(await restarted.ConsumeAsync("mail-user", store.DeriveShortCode(nextJob.Id), password, token));

        var legacyJob = Guid.CreateVersion7();
        var legacyBytes = store.DeriveCode(legacyJob);
        Assert.Equal(Convert.ToHexString(legacyBytes), store.ResolveDeliveryCode(new RecoveryDeliveryJob(
            legacyJob, 1, "email", "synthetic@example.invalid",
            System.Security.Cryptography.SHA256.HashData(legacyBytes))));

        await using var audit = source.CreateCommand("""
            SELECT count(*) FROM platform_provisioning.platform_auth_security_event
            WHERE delivery_channel IN ('email', 'telegram') AND event_kind IN
                ('recovery-delivery-sent', 'recovery-delivery-retry');
            """);
        Assert.Equal(3L, await audit.ExecuteScalarAsync(token));
    }

    private sealed class RecordingRecoveryTransport(RecoveryDeliveryOutcome firstOutcome) : IRecoveryTransport
    {
        public List<(string Destination, string Code)> Messages { get; } = [];

        public Task<RecoveryDeliveryOutcome> SendAsync(string destination, string code, CancellationToken token)
        {
            Messages.Add((destination, code));
            return Task.FromResult(Messages.Count == 1 ? firstOutcome : RecoveryDeliveryOutcome.Sent);
        }
    }
}
