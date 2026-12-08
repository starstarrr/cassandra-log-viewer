using System.ComponentModel.DataAnnotations;

namespace LogShip.Ingest;

internal sealed class IngestOptions
{
    public const string Section = "Ingest";

    [Required]
    [Url]
    public string OpenSearchUrl { get; set; } = "http://localhost:9200";

    /// <summary>Index template installed before the first batch, relative to the content root. Empty skips it.</summary>
    public string IndexTemplatePath { get; set; } = "";

    [Range(1, 50_000)]
    public int MaxEventsPerBatch { get; set; } = 20_000;

    [Range(1, 300)]
    public int OpenSearchTimeoutSeconds { get; set; } = 30;
}
