namespace FinanceApp.Web.Services.AgUi;

// What the result cards draw. They know nothing about skills or parsers: a parser makes one of these, a card draws it.

/// <summary>What a card draws. One model type per kind of card; a skill adapter produces one of them.</summary>
public abstract record CardModel;

public enum CardLevel
{
    Ok,
    Warning,
    Error,
}

/// <summary>One bar. <see cref="Percent"/> is the real value (it may pass 100); the bar itself is clamped to 0-100.</summary>
public sealed record ProgressRow(string Label, string Detail, decimal Percent, CardLevel Level, string? Badge = null);

public sealed record ProgressModel(string Title, IReadOnlyList<ProgressRow> Rows) : CardModel;

public sealed record LineSeries(string Name, IReadOnlyList<double> Values);

public sealed record LineChartModel(string Title, string Summary, IReadOnlyList<string> Labels, IReadOnlyList<LineSeries> Series, string XAxisCaption) : CardModel;
