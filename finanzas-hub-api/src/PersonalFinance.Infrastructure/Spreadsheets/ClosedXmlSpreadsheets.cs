using System.Globalization;
using System.IO.Compression;
using System.Text;
using ClosedXML.Excel;
using PersonalFinance.BuildingBlocks.Application.Abstractions;

namespace PersonalFinance.Infrastructure.Spreadsheets;

/// <summary>Excel workbooks with ClosedXML.</summary>
internal sealed class ClosedXmlSpreadsheets : ISpreadsheets
{
    private const int MaxSheetNameLength = 31;

    // A workbook is a compressed file: a few kilobytes can expand to gigabytes, or claim the whole grid with two cells.
    private const long MaxExpandedBytes = 50 * 1024 * 1024;
    private const int MaxReadRows = 20_000;
    private const int MaxReadColumns = 100;

    /// <summary>
    /// Opening a workbook takes some 300 bytes of memory per cell, and a cell may be 15 bytes that compress to nothing.
    /// A cell with its value is four tags: this is half a million of them, and the template full is under a tenth.
    /// </summary>
    private const int MaxTags = 2_000_000;

    /// <summary>One at a time: several large ones together could take all the memory of the API.</summary>
    private static readonly Lock Reading = new();

    public byte[] Write(IReadOnlyList<SpreadsheetSheet> sheets)
    {
        using var workbook = new XLWorkbook();
        foreach (var sheet in sheets)
        {
            var worksheet = workbook.Worksheets.Add(sheet.Name.Length > MaxSheetNameLength ? sheet.Name[..MaxSheetNameLength] : sheet.Name);
            for (var row = 0; row < sheet.Rows.Count; row++)
            {
                for (var column = 0; column < sheet.Rows[row].Count; column++)
                {
                    var cell = worksheet.Cell(row + 1, column + 1);
                    switch (sheet.Rows[row][column])
                    {
                        case decimal amount:
                            cell.Value = amount;
                            cell.Style.NumberFormat.Format = "#,##0.00";
                            break;
                        case int number:
                            cell.Value = number;
                            break;
                        case DateOnly date:
                            cell.Value = date.ToDateTime(TimeOnly.MinValue);
                            cell.Style.DateFormat.Format = "yyyy-mm-dd";
                            break;
                        case string text:
                            cell.Value = text;
                            break;
                    }
                }
            }

            if (sheet.Rows.Count > 0)
            {
                worksheet.Row(1).Style.Font.Bold = true;
                worksheet.SheetView.FreezeRows(1);
                worksheet.Columns().AdjustToContents(1, Math.Min(sheet.Rows.Count, 200));
            }
        }

        return Save(workbook);
    }

    public byte[] WriteForm(SpreadsheetForm form)
    {
        using var workbook = new XLWorkbook();
        var sheet = workbook.Worksheets.Add(form.Name);
        var help = workbook.Worksheets.Add(form.HelpName);
        var lists = workbook.Worksheets.Add("Listas");
        var nextList = 1;
        foreach (var (index, column) in form.Columns.Index())
        {
            var number = index + 1;
            sheet.Cell(1, number).Value = column.Header;
            sheet.Column(number).Width = column.Width;
            sheet.Column(number).Style.NumberFormat.Format = column.Input switch
            {
                SpreadsheetInput.Date => "dd/mm/yyyy",
                SpreadsheetInput.Amount => "#,##0.00",
                _ => "@"
            };
            if (column.Input == SpreadsheetInput.Text)
            {
                continue;
            }

            var validation = sheet.Range(2, number, form.Rows + 1, number).CreateDataValidation();
            validation.IgnoreBlanks = true;
            validation.ErrorStyle = XLErrorStyle.Stop;
            validation.ErrorTitle = column.Header;
            switch (column.Input)
            {
                case SpreadsheetInput.Date:
                    validation.Date.Between(new DateTime(1990, 1, 1, 0, 0, 0, DateTimeKind.Unspecified), new DateTime(2100, 12, 31, 0, 0, 0, DateTimeKind.Unspecified));
                    validation.ErrorMessage = "Escribe una fecha, como 31/12/2026.";
                    break;
                case SpreadsheetInput.Amount:
                    validation.Decimal.GreaterThan(0);
                    validation.ErrorMessage = "Escribe un número mayor que cero.";
                    break;
                default:
                    validation.List(ListFormula(form, column, lists, ref nextList), true);
                    validation.ErrorMessage = "Elige un valor de la lista.";
                    break;
            }
        }

        foreach (var (index, line) in form.Help.Index())
        {
            help.Cell(index + 1, 1).Value = line;
        }

        help.Column(1).Width = 110;
        help.Column(1).Style.Alignment.WrapText = true;
        lists.Hide();
        var header = sheet.Range(1, 1, 1, form.Columns.Count);
        header.Style.Font.Bold = true;
        header.Style.Fill.BackgroundColor = XLColor.FromHtml("#DDE7F0");
        sheet.SheetView.FreezeRows(1);
        return Save(workbook);
    }

    /// <summary>
    /// Writes the options of a column in the hidden sheet and points to them. Written in the cell itself they could
    /// not pass 255 characters. With a list for each value of another column, the formula looks at that one.
    /// </summary>
    private static string ListFormula(SpreadsheetForm form, SpreadsheetColumn column, IXLWorksheet lists, ref int nextList)
    {
        // What no list answers for offers an empty cell.
        var formula = new StringBuilder();
        foreach (var choices in column.Choices ?? [])
        {
            foreach (var (row, option) in choices.Options.Index())
            {
                lists.Cell(row + 1, nextList).Value = option;
            }

            var letter = lists.Column(nextList).ColumnLetter();
            var range = $"Listas!${letter}$1:${letter}${Math.Max(1, choices.Options.Count)}";
            nextList++;
            if (choices.When is null)
            {
                return range;
            }

            var decider = lists.Column(form.Columns.Index().First(other => other.Item.Header == column.ChoicesBy).Index + 1).ColumnLetter();
            formula.Append(CultureInfo.InvariantCulture, $"IF(${decider}2=\"{choices.When}\",{range},");
        }

        return $"{formula}Listas!$XFD$1{new string(')', column.Choices?.Count ?? 0)}";
    }

    private static byte[] Save(XLWorkbook workbook)
    {
        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return stream.ToArray();
    }

    public IReadOnlyList<IReadOnlyList<string>>? ReadFirstSheet(byte[] content)
    {
        if (!ISpreadsheets.IsWorkbook(content))
        {
            return null;
        }

        try
        {
            using var stream = new MemoryStream(content);
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true))
            {
                if (!IsReasonable(archive))
                {
                    return null;
                }
            }

            stream.Position = 0;
            lock (Reading)
            {
                return ReadFirstSheet(stream);
            }
        }
        catch (Exception exception) when (exception is InvalidDataException or FormatException or ArgumentException or InvalidOperationException
                                              or DocumentFormat.OpenXml.Packaging.OpenXmlPackageException)
        {
            return null;
        }
    }

    private static List<IReadOnlyList<string>>? ReadFirstSheet(MemoryStream stream)
    {
        using var workbook = new XLWorkbook(stream);
        var worksheet = workbook.Worksheets.FirstOrDefault();
        if (worksheet?.RangeUsed() is not { } used)
        {
            return [];
        }

        var lastColumn = used.LastColumn().ColumnNumber();
        if (used.RowCount() > MaxReadRows || lastColumn > MaxReadColumns)
        {
            return null;
        }

        return used.Rows()
            .Select(row => (IReadOnlyList<string>)Enumerable.Range(1, lastColumn).Select(column => Text(row.WorksheetRow().Cell(column))).ToList())
            .ToList();
    }

    /// <summary>Whether what it expands to, counted and not as it claims, is something a person could have written.</summary>
    private static bool IsReasonable(ZipArchive archive)
    {
        var (bytes, tags, buffer) = (0L, 0L, new byte[81_920]);
        foreach (var entry in archive.Entries)
        {
            using var part = entry.Open();
            int read;
            while ((read = part.Read(buffer)) > 0)
            {
                bytes += read;
                tags += buffer.AsSpan(0, read).Count((byte)'<');
                if (bytes > MaxExpandedBytes || tags > MaxTags)
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>
    /// A cell as the bank table reader expects it: ISO dates and invariant numbers. A formula is what Excel left
    /// calculated: one is never calculated here, where a hostile one could bring the process down.
    /// </summary>
    private static string Text(IXLCell cell)
    {
        var value = cell.CachedValue;
        return value.Type switch
        {
            XLDataType.DateTime => value.GetDateTime().ToString(value.GetDateTime().TimeOfDay == TimeSpan.Zero ? "yyyy-MM-dd" : "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
            XLDataType.Number => value.GetNumber().ToString(CultureInfo.InvariantCulture),
            XLDataType.Boolean => value.GetBoolean() ? "true" : "false",
            XLDataType.Text => value.GetText().Trim(),
            _ => string.Empty
        };
    }
}
