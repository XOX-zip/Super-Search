using System.ComponentModel;
using System.Windows;

namespace SuperSearch;

sealed class ResultRow : INotifyPropertyChanged
{
    int _rank;

    public ResultRow(SearchResult result, int rank)
    {
        Result = result;
        _rank = rank;
    }

    public SearchResult Result { get; }

    public int Rank
    {
        get => _rank;
        set
        {
            if (_rank == value) return;
            _rank = value;
            Raise(nameof(RankText));
        }
    }

    public string RankText => _rank.ToString("00");

    public string Title => Result.Title;

    public string Url => Result.Url;

    public string Snippet => string.IsNullOrWhiteSpace(Result.Snippet) ? "（无摘要）" : Result.Snippet;

    public string Host => Result.Host;

    public string ScoreText => $"评分 {Result.Score:F1}";

    public string PageText => $"第 {Result.Page} 页";

    public string AiTag => "AI 精筛";

    public Visibility AiVisibility => Result.FromAi ? Visibility.Visible : Visibility.Collapsed;

    public event PropertyChangedEventHandler? PropertyChanged;

    void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

sealed class SideItem
{
    public string Title { get; init; } = "";
    public string Subtitle { get; init; } = "";
    public bool IsFavorite { get; init; }
    public object Payload { get; init; } = "";
}
