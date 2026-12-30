namespace PersonalFinance.BuildingBlocks.Application;

/// <summary>
/// Dates inside the text of a notice or an email. The month goes in words: each person chooses their date format, and
/// 05/12 would read as December for some and May for others.
/// </summary>
public static class SpanishDates
{
    private static readonly string[] Months =
        ["enero", "febrero", "marzo", "abril", "mayo", "junio", "julio", "agosto", "septiembre", "octubre", "noviembre", "diciembre"];

    /// <summary>"5 de diciembre de 2026".</summary>
    public static string Long(DateOnly date) => $"{date.Day} de {Months[date.Month - 1]} de {date.Year}";
}
