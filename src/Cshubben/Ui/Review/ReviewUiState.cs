using Cshubben.Core.Features.Review;

namespace Cshubben.Ui.Review;

/// <summary>The question panel for picked lines. Answer is null until Claude replied.</summary>
sealed record AskState(string Path, CodeSelection Selection, string Question, bool Running, Cshubben.Core.Features.Claude.ClaudeResult? Answer);

/// <summary>Where the inline composer is open and what it starts with.</summary>
sealed record ComposerState(string Path, int Line, DiffSide Side, int? StartLine, string Initial, string? EditPendingId = null);

/// <summary>An open "apply suggestion" preview under one comment.</summary>
/// <summary>The Claude review of the pull request: while it runs, what it found and how it was checked, and which findings the user has dealt with.</summary>
sealed record FindingsState
{
    public bool Running { get; init; }

    /// <summary>The running review reads the code of the pull request, not only the diff.</summary>
    public bool WithCode { get; init; }

    public bool Hidden { get; init; }

    public FindingsResult? Result { get; init; }

    public string Error { get; init; } = string.Empty;

    public string Meta { get; init; } = string.Empty;

    /// <summary>What the second look at the findings did, or why it could not be made.</summary>
    public string Check { get; init; } = string.Empty;

    /// <summary>The second look failed: the findings are shown, but nobody has tried to show that they are wrong.</summary>
    public bool Unchecked { get; init; }

    /// <summary>Says what Claude did not see (lock files, generated code, a cut diff).</summary>
    public string Note { get; init; } = string.Empty;

    /// <summary>What else Claude was shown (threads, checks, linked issues, rules), from the pull request context.</summary>
    public string Basis { get; init; } = string.Empty;

    /// <summary>Whether the lookup tools worked (see <c>ToolStatus</c>).</summary>
    public string Lookups { get; init; } = string.Empty;

    public IReadOnlyList<string> Handled { get; init; } = Array.Empty<string>();
}

sealed record SuggestionState(string ThreadId, string CommentId, SuggestionRequest Request, SuggestionPlan Plan);

/// <summary>
/// All state of the review workspace in one immutable record, updated with a reducer so that async results never
/// overwrite changes the user made in the meantime.
/// </summary>
sealed record ReviewUiState
{
    public ReviewSession Session { get; init; } = new ReviewSession(string.Empty);

    public IReadOnlyList<ReviewThread> Threads { get; init; } = Array.Empty<ReviewThread>();

    public string? SelectedPath { get; init; }

    public bool ShowSince { get; init; }

    public bool Split { get; init; }

    public string Filter { get; init; } = string.Empty;

    public bool FilterFocused { get; init; }

    public IReadOnlyCollection<string> CollapsedDirs { get; init; } = Array.Empty<string>();

    public IReadOnlyCollection<string> ExpandedFiles { get; init; } = Array.Empty<string>();

    /// <summary>Keys "path|gap-N" of expanded context gaps.</summary>
    public IReadOnlyCollection<string> ExpandedGaps { get; init; } = Array.Empty<string>();

    public IReadOnlyDictionary<string, IReadOnlyList<string>> FileLines { get; init; } =
        new Dictionary<string, IReadOnlyList<string>>();

    public ComposerState? Composer { get; init; }

    public string? ReplyThreadId { get; init; }

    public string? EditCommentId { get; init; }

    public string? FocusedThreadId { get; init; }

    public string? CursorKey { get; init; }

    /// <summary>Resolved threads the reviewer opened again.</summary>
    public IReadOnlyCollection<string> OpenResolved { get; init; } = Array.Empty<string>();

    public bool SubmitOpen { get; init; }

    public bool HelpOpen { get; init; }

    public SuggestionState? Suggestion { get; init; }

    public bool FindOpen { get; init; }

    /// <summary>Row key where a range of lines was marked, to ask about the lines up to the cursor.</summary>
    public string? MarkKey { get; init; }

    /// <summary>The open "ask Claude about these lines" panel.</summary>
    public AskState? Ask { get; init; }

    public FindingsState? Findings { get; init; }

    public string FindQuery { get; init; } = string.Empty;

    /// <summary>Index of the current match, -1 before the first jump.</summary>
    public int FindIndex { get; init; } = -1;

    public bool FindFocused { get; init; }

    /// <summary>Changes whenever the find box or the file filter should take keyboard focus.</summary>
    public int FindFocusNonce { get; init; }

    public int FilterFocusNonce { get; init; }

    /// <summary>Narrow layout: 0 shows the file list, 1 the diff.</summary>
    public int Screen { get; init; }

    public string Error { get; init; } = string.Empty;

    public string Info { get; init; } = string.Empty;

    public bool Busy { get; init; }

    /// <summary>Row key to bring into view; ScrollNonce changes so the same key can be requested twice.</summary>
    public string? ScrollKey { get; init; }

    public int ScrollNonce { get; init; }

    /// <summary>Raised when a large hunk finished highlighting in the background, so its rows are drawn again in colour.</summary>
    public int HighlightNonce { get; init; }

    public bool ShowCommits { get; init; }

    public bool ShowResolved { get; init; }

    public bool ShowDescription { get; init; }

    /// <summary>Wrap long code lines. On by default: without it long lines are cut off and the diff has no horizontal scroll.</summary>
    public bool Wrap { get; init; } = true;

    /// <summary>True while a text box has focus or a dialog is open: single-key shortcuts must stay quiet then.</summary>
    public bool Typing =>
        Composer is not null || ReplyThreadId is not null || EditCommentId is not null || SubmitOpen || HelpOpen || FilterFocused || FindFocused || Ask is not null || Findings is { Hidden: false };
}
