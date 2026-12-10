using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using PdmVariableStudio.Core.Abstractions;
using PdmVariableStudio.Core.Diff;
using PdmVariableStudio.Core.Domain;
using PdmVariableStudio.Core.Journal;
using PdmVariableStudio.Core.Results;
using PdmVariableStudio.Core.Services;
using PdmVariableStudio.Tests.Fakes;
using Xunit;

namespace PdmVariableStudio.Tests.Apply;

/// <summary>
/// 1.3.0 incelemesinde bulunan uygulama, geri alma ve günlük hatalarının nöbetçileri.
/// </summary>
public class ApplyIntegrityTests : IDisposable
{
    private static readonly PdmVariableDefinition Material =
        new(23, "Material", PdmVariableType.Text, displayName: "Malzeme");

    private static readonly PdmVariableDefinition Weight =
        new(41, "Weight", PdmVariableType.Float, displayName: "Ağırlık");

    private readonly string _journalRoot;
    private readonly FakeVault _vault = new();
    private readonly FakeLog _log = new();
    private readonly JsonlOperationJournal _journal;

    public ApplyIntegrityTests()
    {
        _journalRoot = Path.Combine(Path.GetTempPath(), "pvs-integrity-" + Guid.NewGuid().ToString("N"));
        _journal = new JsonlOperationJournal(_journalRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_journalRoot))
            {
                Directory.Delete(_journalRoot, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }

    // ------------------------------------------------------- seçim dondurma

    [Fact]
    public void UygulamaSirasindaIsaretlenenHucre_YenidenDogrulanmadanYazilmaz()
    {
        // Arayuz onay kutulari uygulama surerken aciktir ve ApplyService secimi her dosyada
        // YENIDEN okuyordu. Sonradan isaretlenen hucre yeniden dogrulamaya hic girmeden
        // yaziliyor, baskasinin degerini eziyordu.
        var first = _vault.AddFile(1, 10, "A.sldprt").Identity;
        var second = _vault.AddFile(2, 10, "B.sldprt").Identity;
        _vault.SetValue(first, ConfigurationKey.FileLevel, Material, Text("A1"));
        _vault.SetValue(second, ConfigurationKey.FileLevel, Material, Text("B1"));
        _vault.SetValue(second, ConfigurationKey.FileLevel, Weight, Float(1m));

        var changeSet = BuildChangeSet(
            (first, Material, Text("A1"), Text("A2")),
            (second, Material, Text("B1"), Text("B2")),
            (second, Weight, Float(1m), Float(2m)));

        var lateCell = changeSet.Cells.Single(c => c.Variable.VariableId == Weight.VariableId);
        lateCell.IsSelected = false;

        // Önizlemeden sonra başka biri ağırlığı değiştirdi.
        _vault.SimulateExternalChange(second, ConfigurationKey.FileLevel, Weight, Float(9m));

        // Birinci dosya yazılırken kullanıcı ağırlık hücresini işaretliyor.
        var progress = new SyncProgress(p =>
        {
            if (p.Current == 1)
            {
                lateCell.IsSelected = true;
            }
        });

        var apply = new ApplyService(_vault, _vault, _vault, _vault, _journal, _log);
        var result = apply.Apply(changeSet, Consented(), progress);

        Assert.True(result.IsSuccess);
        Assert.Equal("9", _vault.GetValue(second, ConfigurationKey.FileLevel, Weight).ToStorageString());
        Assert.Equal("B2", _vault.GetValue(second, ConfigurationKey.FileLevel, Material).ToStorageString());
        Assert.DoesNotContain(result.Value.Operation.Entries, e => e.Variable.VariableId == Weight.VariableId);
    }

    // ------------------------------------------------------- niyet satırı

    [Fact]
    public void NiyetSatiriYazilamazsa_DosyayaYazilmazVeCheckOutGeriAlinir()
    {
        // WriteIntent'in sonucu yok sayiliyordu: gunluk Begin'den sonra kopsa bile PDM'ye
        // yaziliyordu — geri alinamayacak bir degisiklik.
        var file = _vault.AddFile(1, 10, "A.sldprt").Identity;
        _vault.SetValue(file, ConfigurationKey.FileLevel, Material, Text("A"));

        var changeSet = BuildChangeSet((file, Material, Text("A"), Text("B")));
        var journal = new IntentFailingJournal(_journal);
        var apply = new ApplyService(_vault, _vault, _vault, _vault, journal, _log);

        var result = apply.Apply(changeSet, Consented());

        Assert.True(result.IsSuccess);
        Assert.Equal(OperationOutcomeKind.Failed, result.Value.Outcome);
        Assert.Equal(0, _vault.WriteCallCount);
        Assert.Equal("A", _vault.GetValue(file, ConfigurationKey.FileLevel, Material).ToStorageString());
        Assert.Contains(1, _vault.UndoneCheckoutFileIds);
        Assert.Equal(IssueCode.JournalWriteFailed, changeSet.Cells[0].Reason);
    }

    // --------------------------------------------------------- check-in

    [Fact]
    public void CheckInHatasi_KullaniciyaBildirilir()
    {
        // Yalnizca gunluge yaziliyordu; dosya kullanicinin haberi olmadan cekili kaliyordu.
        var file = _vault.AddFile(1, 10, "A.sldprt").Identity;
        _vault.SetValue(file, ConfigurationKey.FileLevel, Material, Text("A"));
        _vault.FailCheckInForFileIds.Add(1);

        var changeSet = BuildChangeSet((file, Material, Text("A"), Text("B")));
        var apply = new ApplyService(_vault, _vault, _vault, _vault, _journal, _log);

        var result = apply.Apply(changeSet, new ApplyOptions { CheckoutConsent = true, CheckInAfterApply = true });

        Assert.True(result.IsSuccess);
        Assert.Contains(result.Value.Issues, i => i.Code == IssueCode.CheckInFailed && i.Context == "A.sldprt");
    }

    // ---------------------------------------------------------- geri alma

    [Fact]
    public void BasarisizGeriAlma_IslemiGeriAlinmisIsaretlemez()
    {
        // LinkUndo sonuca bakmadan cagriliyordu: check-out duserse hicbir sey geri alinmadan
        // islem "geri alindi" gorunuyor ve bir daha denenemiyordu.
        var apply = new ApplyService(_vault, _vault, _vault, _vault, _journal, _log);
        var undo = new UndoService(_vault, _vault, _journal, apply, _log);

        var file = _vault.AddFile(1, 10, "A.sldprt").Identity;
        _vault.SetValue(file, ConfigurationKey.FileLevel, Material, Text("A"));
        var applied = apply.Apply(BuildChangeSet((file, Material, Text("A"), Text("B"))), Consented());
        var operationId = applied.Value.Operation.OperationId;

        _vault.FailCheckoutForFileIds.Add(1);
        var failed = undo.Undo(undo.BuildPreview(operationId).Value, Consented());
        Assert.Equal(OperationOutcomeKind.Failed, failed.Value.Outcome);
        Assert.False(_journal.ListOperations(_vault.Vault).Single(o => o.OperationId == operationId).IsUndone);

        _vault.FailCheckoutForFileIds.Clear();
        var retry = undo.BuildPreview(operationId);
        Assert.True(retry.IsSuccess);

        var done = undo.Undo(retry.Value, Consented());
        Assert.Equal(OperationOutcomeKind.Success, done.Value.Outcome);
        Assert.Equal("A", _vault.GetValue(file, ConfigurationKey.FileLevel, Material).ToStorageString());
        Assert.True(_journal.ListOperations(_vault.Vault).Single(o => o.OperationId == operationId).IsUndone);
    }

    // ------------------------------------------------------------- günlük

    [Fact]
    public void CokmusIslem_GecmisteYarimKaldiOlarakListelenir()
    {
        // Ozet satiri yalnizca Complete() icinde yaziliyordu ve gecmis yalnizca indeksi
        // okuyordu: "niyet var, sonuc yok" kurtarmasina tam da cokmede ulasilamiyordu.
        var operation = new ApplyOperation(Guid.NewGuid(), OperationType.Apply, DateTime.UtcNow,
            _vault.Vault, "win", "pdm");
        Assert.True(_journal.Begin(operation).IsSuccess);

        var file = new PdmFileIdentity(1, 10, "A.sldprt", "\\A.sldprt");
        var entry = new ApplyOperationEntry(file, ConfigurationKey.FileLevel, Material, Text("A"), Text("B"), 0);
        Assert.True(_journal.WriteIntent(operation.OperationId, entry).IsSuccess);

        // Süreç burada ölüyor: sonuç ve Complete yok. Yeni bir süreç günlüğü açar.
        var reopened = new JsonlOperationJournal(_journalRoot);
        var listed = reopened.ListOperations(_vault.Vault);

        var crashed = Assert.Single(listed);
        Assert.Equal(operation.OperationId, crashed.OperationId);
        Assert.Equal(OperationOutcomeKind.Incomplete, crashed.Outcome);
        Assert.Equal(1, crashed.FileCount);
    }

    [Fact]
    public void IndekstekiYarimSatir_SonrakiIslemiBozmaz()
    {
        // Yarim kalmis son satira dogrudan eklenince yeni ozet onunla birlesiyor ve saglam bir
        // islem gecmisten kayboluyordu.
        var first = CompleteEmptyOperation();

        var indexPath = Directory.GetFiles(_journalRoot, "index.jsonl", SearchOption.AllDirectories).Single();
        File.AppendAllText(indexPath, "{\"t\":\"op\",\"opId\":\"yarim", Encoding.UTF8);

        var second = CompleteEmptyOperation();

        var listed = _journal.ListOperations(_vault.Vault).Select(o => o.OperationId).ToList();
        Assert.Contains(first, listed);
        Assert.Contains(second, listed);
    }

    // ------------------------------------------------------------ yardımcı

    private Guid CompleteEmptyOperation()
    {
        var operation = new ApplyOperation(Guid.NewGuid(), OperationType.Apply, DateTime.UtcNow,
            _vault.Vault, "win", "pdm")
        {
            Outcome = OperationOutcomeKind.Success,
        };

        Assert.True(_journal.Begin(operation).IsSuccess);
        Assert.True(_journal.Complete(operation).IsSuccess);
        return operation.OperationId;
    }

    private static VariableValue Text(string value) => VariableValue.FromText(value);

    private static VariableValue Float(decimal value) => VariableValue.FromFloat(value);

    private static ApplyOptions Consented() => new() { CheckoutConsent = true };

    private ChangeSet BuildChangeSet(
        params (PdmFileIdentity File, PdmVariableDefinition Variable, VariableValue Original, VariableValue Requested)[] specs)
    {
        var cells = new List<CellChange>();
        var plans = new List<FileApplyPlan>();

        foreach (var spec in specs)
        {
            var current = _vault.GetValue(spec.File, ConfigurationKey.FileLevel, spec.Variable);

            var cell = new CellChange(
                new CellCoordinate(spec.File, ConfigurationKey.FileLevel, spec.Variable.VariableId),
                spec.Variable,
                exportRowId: 1,
                spec.Original,
                current,
                spec.Requested);

            var checkout = _vault.GetCheckoutState(spec.File).ValueOr(CheckoutState.NotCheckedOut);
            ThreeWayDiffEngine.Evaluate(cell, new WriteContext(checkout, hasWritePermission: true));
            cell.IsSelected = cell.CanApply;
            cells.Add(cell);

            var plan = plans.FirstOrDefault(p => p.File.Equals(spec.File));
            if (plan is null)
            {
                plan = new FileApplyPlan(spec.File, checkout, CheckoutAction.CheckOut);
                plans.Add(plan);
            }

            plan.Cells.Add(cell);
        }

        return new ChangeSet(_vault.Vault, Guid.NewGuid(), "test.xlsx", cells, plans, Array.Empty<ValidationIssue>());
    }

    /// <summary>
    /// Raporu çağıranın thread'inde, anında çalıştırır (<see cref="Progress{T}"/> ise bir
    /// senkronizasyon bağlamına postalar ve test sırasında hiç çalışmayabilir).
    /// </summary>
    private sealed class SyncProgress : IProgress<ApplyProgress>
    {
        private readonly Action<ApplyProgress> _handler;

        public SyncProgress(Action<ApplyProgress> handler) => _handler = handler;

        public void Report(ApplyProgress value) => _handler(value);
    }

    /// <summary>Gerçek günlüğe yazar ama niyet satırlarını reddeder (disk dolu / paylaşım koptu).</summary>
    private sealed class IntentFailingJournal : IOperationJournal
    {
        private readonly IOperationJournal _inner;

        public IntentFailingJournal(IOperationJournal inner) => _inner = inner;

        public OperationOutcome Begin(ApplyOperation operation) => _inner.Begin(operation);

        public OperationOutcome WriteIntent(Guid operationId, ApplyOperationEntry entry) =>
            OperationOutcome.Failure(IssueCode.JournalWriteFailed, "Disk dolu (sahte).");

        public OperationOutcome WriteResult(Guid operationId, ApplyOperationEntry entry) =>
            _inner.WriteResult(operationId, entry);

        public OperationOutcome Complete(ApplyOperation operation) => _inner.Complete(operation);

        public OperationOutcome LinkUndo(Guid originalOperationId, Guid undoOperationId) =>
            _inner.LinkUndo(originalOperationId, undoOperationId);

        public IReadOnlyList<ApplyOperation> ListOperations(VaultIdentity vault, int maxCount = 100) =>
            _inner.ListOperations(vault, maxCount);

        public OperationOutcome<ApplyOperation> LoadOperation(VaultIdentity vault, Guid operationId) =>
            _inner.LoadOperation(vault, operationId);
    }
}
