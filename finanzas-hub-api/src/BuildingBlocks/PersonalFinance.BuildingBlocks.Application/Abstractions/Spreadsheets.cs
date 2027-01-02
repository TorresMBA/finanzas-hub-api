namespace PersonalFinance.BuildingBlocks.Application.Abstractions;

/// <summary>
/// One sheet of a workbook. A cell is a <see cref="string"/>, a <see cref="decimal"/>, an <see cref="int"/>, a
/// <see cref="DateOnly"/> or null; the first row is taken as the header.
/// </summary>
public sealed record SpreadsheetSheet(string Name, IReadOnlyList<IReadOnlyList<object?>> Rows);

/// <summary>What goes in a column of a form, which also says how its cells look.</summary>
public enum SpreadsheetInput
{
    Text,
    Date,
    Amount,
    Choice
}

/// <summary>The options of a list. With <paramref name="When"/>, only for the rows whose deciding column says that.</summary>
public sealed record SpreadsheetChoices(string? When, IReadOnlyList<string> Options);

/// <param name="Choices">For a <see cref="SpreadsheetInput.Choice"/>: its list, or one for each value of another column.</param>
/// <param name="ChoicesBy">The header of the column that decides which list is offered.</param>
public sealed record SpreadsheetColumn(
    string Header, int Width, SpreadsheetInput Input = SpreadsheetInput.Text, IReadOnlyList<SpreadsheetChoices>? Choices = null, string? ChoicesBy = null);

/// <summary>A sheet to fill in by hand, which only takes in each column what belongs there, and another one that explains it.</summary>
/// <param name="Rows">How many rows can be filled in.</param>
public sealed record SpreadsheetForm(string Name, IReadOnlyList<SpreadsheetColumn> Columns, int Rows, string HelpName, IReadOnlyList<string> Help);

/// <summary>Writes and reads Excel workbooks (.xlsx), so the modules never depend on the library that does it.</summary>
public interface ISpreadsheets
{
    byte[] Write(IReadOnlyList<SpreadsheetSheet> sheets);

    byte[] WriteForm(SpreadsheetForm form);

    /// <summary>
    /// The cells of the first sheet as text, row by row: dates as <c>2026-10-01</c> and numbers with a point for
    /// decimals. Null when the content is not a workbook.
    /// </summary>
    IReadOnlyList<IReadOnlyList<string>>? ReadFirstSheet(byte[] content);

    /// <summary>Whether the content looks like a workbook: an .xlsx file is a zip archive.</summary>
    static bool IsWorkbook(byte[] content) => content is [0x50, 0x4B, 0x03, 0x04, ..];
}
