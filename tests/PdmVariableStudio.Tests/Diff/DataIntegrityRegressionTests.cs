using System;
using System.Globalization;
using System.Linq;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using PdmVariableStudio.Core.Diff;
using PdmVariableStudio.Core.Domain;
using PdmVariableStudio.Core.Journal;
using PdmVariableStudio.Core.Results;
using PdmVariableStudio.Core.Services;
using PdmVariableStudio.Core.Workbook;
using PdmVariableStudio.Tests.Workbook;
using Xunit;

namespace PdmVariableStudio.Tests.Diff;

/// <summary>
/// 1.3.0 incelemesinde bulunan sessiz veri bozulmalarının nöbetçileri. Her test, düzeltmeden
/// önce yanlış değeri PDM'ye götüren yolu yeniden kurar.
/// </summary>
public class DataIntegrityRegressionTests
{
    private static readonly CultureInfo Tr = CultureInfo.GetCultureInfo("tr-TR");
    private static readonly CultureInfo Us = CultureInfo.GetCultureInfo("en-US");

    // ------------------------------------------------------------------ tarih

    [Theory]
    [InlineData("05.03.2026")]
    [InlineData("05/03/2026")]
    [InlineData("5.3.2026")]
    public void TurkceTarih_GunVeAyYerDegistirmez(string text)
    {
        // Invariant once deneniyordu ve AY onde okunuyordu: 5 Mart, 3 Mayis olarak yaziliyordu.
        // Gun 12'den buyukse invariant reddettigi icin dogru cikiyordu; mevcut test (14.03)
        // bu yuzden hatayi gormuyordu.
        var value = VariableValue.FromRawText(text, PdmVariableType.Date, Tr);

        Assert.Equal(VariableValueKind.Date, value.Kind);
        Assert.Equal("2026-03-05", value.ToStorageString());
    }

    [Fact]
    public void AbdKulturuyleTarih_AyOndeOkunur()
    {
        // Kural "Turkce" degil "kullanicinin kulturu": ABD bolge ayarli bir kullanici icin
        // 05/03/2026 3 Mayis'tir.
        var value = VariableValue.FromRawText("05/03/2026", PdmVariableType.Date, Us);

        Assert.Equal("2026-05-03", value.ToStorageString());
    }

    [Fact]
    public void SaklamaBicimi_KulturdenBagimsizOkunur()
    {
        // _Rows ve gunluk ISO yazar; kullanicinin kulturu ne olursa olsun ayni gun okunmali.
        Assert.Equal("2026-03-05", VariableValue.FromRawText("2026-03-05", PdmVariableType.Date, Us).ToStorageString());
        Assert.Equal("2026-03-05", VariableValue.FromStorage("2026-03-05", PdmVariableType.Date).ToStorageString());
    }

    // ------------------------------------------------------------- sayı sınırları

    [Theory]
    [InlineData(1e30, PdmVariableType.Float)]
    [InlineData(-1e30, PdmVariableType.Float)]
    [InlineData(double.NaN, PdmVariableType.Float)]
    [InlineData(double.PositiveInfinity, PdmVariableType.Float)]
    [InlineData(1e20, PdmVariableType.Int)]
    public void AsiriBuyukSayisalHucre_IstisnaAtmazAyristirilamazOlur(double raw, PdmVariableType type)
    {
        // OverflowException ImportService'ten sizip tum ice aktarmayi dusuruyordu.
        var value = VariableValue.From(raw, type);

        Assert.True(value.IsUnparseable);
    }

    [Fact]
    public void AsiriBuyukTamsayiMetni_IstisnaAtmaz()
    {
        var value = VariableValue.FromRawText("99999999999999999999", PdmVariableType.Int, Tr);

        Assert.True(value.IsUnparseable);
    }

    [Fact]
    public void KesirliSayisalHucre_TamsayiAlaninaKirpilarakYazilmaz()
    {
        // 12.7 sessizce 12 oluyordu; metin "12,7" ise reddediliyordu. Iki yol artik tutarli.
        Assert.True(VariableValue.From(12.7d, PdmVariableType.Int).IsUnparseable);
        Assert.True(VariableValue.FromRawText("12,7", PdmVariableType.Int, Tr).IsUnparseable);
    }

    [Fact]
    public void TamSayiyaDenkSayisalHucre_TamsayiOlarakKabulEdilir()
    {
        var value = VariableValue.From(12d, PdmVariableType.Int);

        Assert.Equal(VariableValueKind.Int, value.Kind);
        Assert.Equal("12", value.ToStorageString());
    }

    // --------------------------------------------------------- formül hücreleri

    [Fact]
    public void FormulMetinSonucu_BastakiSifirlariKorur()
    {
        // t="str" hucre turu ele alinmiyordu; "00123" sayi diye okunup PDM'ye "123" yaziliyordu.
        var raw = ReadVariableCellAfter(cell =>
        {
            cell.InlineString = null;
            cell.DataType = CellValues.String;
            cell.CellFormula = new CellFormula("\"00\"&\"123\"");
            cell.CellValue = new CellValue("00123");
        });

        Assert.Equal("00123", raw);
        Assert.Equal("00123", VariableValue.From(raw, PdmVariableType.Text).ToStorageString());
    }

    [Fact]
    public void FormulHatasi_MetinDegiskenindeBileYazilamaz()
    {
        // "#REF!" duz metin olarak tasiniyordu; METIN degiskeninde gecerli bir deger sayilip
        // PDM'ye yazilirdi.
        var raw = ReadVariableCellAfter(cell =>
        {
            cell.InlineString = null;
            cell.DataType = CellValues.Error;
            cell.CellFormula = new CellFormula("A1/0");
            cell.CellValue = new CellValue("#DIV/0!");
        });

        var value = VariableValue.From(raw, PdmVariableType.Text);

        Assert.True(value.IsUnparseable);
        Assert.Equal(ChangeStatus.ValidationError,
            ThreeWayDiffEngine.Classify(VariableValue.FromText("A"), VariableValue.FromText("A"), value));
    }

    [Fact]
    public void HesaplanmamisFormul_DegeriTemizlemeyeDonusmez()
    {
        // Onbellek degeri olmayan formul null -> Empty -> "PDM degerini temizle" demekti.
        var raw = ReadVariableCellAfter(cell =>
        {
            cell.InlineString = null;
            cell.DataType = null;
            cell.CellFormula = new CellFormula("B2&\"x\"");
            cell.CellValue = null;
        });

        Assert.True(VariableValue.From(raw, PdmVariableType.Text).IsUnparseable);
    }

    // -------------------------------------------------------- okunamayan değer

    [Fact]
    public void OkunamayanGuncelDeger_GuvenliDegisiklikSayilmaz()
    {
        // Okuma hatasi Empty donuyordu: disa aktarimda bos olan alan "hala bos" sanilip
        // gercek deger SafeChange ile eziliyordu.
        var status = ThreeWayDiffEngine.Classify(
            VariableValue.Empty,
            VariableValue.Unreadable,
            VariableValue.FromText("YENI"));

        Assert.Equal(ChangeStatus.Conflict, status);
    }

    [Fact]
    public void OkunamayanGuncelDeger_DokunulmamisHucreyiDegistirmez()
    {
        var status = ThreeWayDiffEngine.Classify(
            VariableValue.FromText("A"),
            VariableValue.Unreadable,
            VariableValue.FromText("A"));

        Assert.Equal(ChangeStatus.Unchanged, status);
    }

    [Fact]
    public void OkunamayanGuncelDeger_GeriAlmadaYazilmaz()
    {
        // Biz "" yazmistik; okuma hatasi "" sayilinca C == B denip eski deger baskasinin
        // yeni degerinin uzerine yaziliyordu.
        var file = new PdmFileIdentity(1, 10, "a.sldprt", "\\a.sldprt");
        var variable = new PdmVariableDefinition(23, "Material", PdmVariableType.Text);
        var entry = new ApplyOperationEntry(file, ConfigurationKey.FileLevel, variable,
            VariableValue.FromText("ESKI"), VariableValue.Empty, fileVersion: 0)
        {
            Result = EntryResult.Applied,
        };

        var snapshot = new PdmFileSnapshot(
            file,
            currentVersion: 1,
            CheckoutState.NotCheckedOut,
            stateName: null,
            new[] { ConfigurationKey.FileLevel },
            new System.Collections.Generic.Dictionary<CellCoordinate, VariableValue>
            {
                [new CellCoordinate(file, ConfigurationKey.FileLevel, variable.VariableId)] = VariableValue.Unreadable,
            },
            hasWritePermission: true);

        var candidate = UndoService.Evaluate(entry, snapshot);

        Assert.Equal(UndoStatus.Unavailable, candidate.Status);
        Assert.Equal(IssueCode.ValueUnreadable, candidate.Reason);
    }

    // --------------------------------------------------------------- yardımcı

    private static object? ReadVariableCellAfter(Action<Cell> mutate)
    {
        using var fx = new WorkbookFixture().Write();
        var column = fx.Headers().ToList().IndexOf("Malzeme") + 1;
        Assert.True(column > 0);

        using (var document = SpreadsheetDocument.Open(fx.Path_, true))
        {
            var workbookPart = document.WorkbookPart!;
            var sheet = workbookPart.Workbook.Descendants<Sheet>()
                .First(s => s.Name?.Value == WorkbookSchema.VariablesSheet);
            var part = (WorksheetPart)workbookPart.GetPartById(sheet.Id!.Value!);
            var reference = WorkbookWriter.ColumnName(column) + "2";
            var cell = part.Worksheet.Descendants<Cell>().First(c => c.CellReference?.Value == reference);

            mutate(cell);
            part.Worksheet.Save();
        }

        var workbook = fx.Read();
        var row = workbook.Rows.First(r => r.ExportRowId == 1);
        var index = workbook.Variables.ToList().FindIndex(v => v.Name == "Material");
        return row.RawExcelValues[index];
    }
}
