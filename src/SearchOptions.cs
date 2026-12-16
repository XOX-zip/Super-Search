namespace SuperSearch;

public sealed class SearchOptions
{
    public int Limit { get; set; } = 10;
    public bool NoAi { get; set; }
    public string? Site { get; set; }
    public bool FilterJunk { get; set; } = true;
    public bool Dedupe { get; set; } = true;
    public bool UseCache { get; set; } = true;
}
