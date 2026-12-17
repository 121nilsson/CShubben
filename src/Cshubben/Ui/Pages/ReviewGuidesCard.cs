using Cshubben.Core.Features.Claude;
using Cshubben.Core.Features.Review;
using Cshubben.Core.Logic;
using Cshubben.Core.Shared;
using Cshubben.Services;
using Cshubben.Ui.Assist;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Reactor.Layout;
using Microsoft.UI.Xaml;
using static Microsoft.UI.Reactor.Factories;

namespace Cshubben.Ui.Pages;

/// <summary>
/// Settings card for review guides: the user's own notes per organisation or repository that go into every Claude review of it. A guide is
/// written here by hand or from a draft Claude writes after reading the local clones, and is saved only when the user presses Save. The card
/// also shows the base prompt every review starts from, read-only, so the user can see what the guide adds to.
/// </summary>
sealed class ReviewGuidesCard : Component<PageContext>
{
    private const string Mono = "Cascadia Mono, Consolas";

    public override Element Render()
    {
        var services = Props.Services;
        var settings = Props.Settings;
        var store = ReviewGuides.Store;

        var (version, setVersion) = UseState(0, true);
        var (selected, setSelected) = UseState<string?>(AppOptions.OpenGuide);
        var (text, setText) = UseState(AppOptions.OpenGuide is { } start ? store.Get(start)?.Text ?? "" : "");
        var (scopeInput, setScopeInput) = UseState("");
        var (message, setMessage) = UseState("", true);
        var (drafting, setDrafting) = UseState(false, true);
        var (showBase, setShowBase) = UseState(AppOptions.OpenGuide is not null);
        _ = version;

        var guides = store.All();
        var now = DateTimeOffset.UtcNow;
        var clones = ReviewGuides.ClonesToRead(settings.ClonesFolder);

        void Open(string scope)
        {
            setSelected(scope);
            setText(store.Get(scope)?.Text ?? "");
            setMessage("");
        }

        void Add()
        {
            if (ReviewGuideScope.Normalize(scopeInput) is not { } scope)
            {
                setMessage("Write an organisation (acme) or a repository (acme/api).");
                return;
            }

            setScopeInput("");
            Open(scope);
        }

        void Save()
        {
            if (selected is null) return;
            try
            {
                var saved = store.Put(selected, text, DateTimeOffset.UtcNow);
                setMessage(saved is null ? "The guide for " + selected + " was removed." : "Saved. Every review of " + selected + " uses it from now on.");
                if (saved is null) setSelected(null);
                setVersion(version + 1);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                setMessage("Could not save: " + ex.Message);
            }
        }

        void Draft()
        {
            if (selected is null || drafting) return;
            var scope = selected;
            setDrafting(true);
            setMessage("Claude is reading " + (clones is null ? "nothing (no clones folder): a skeleton only" : "the local clones") + "…");
            _ = Task.Run(async () =>
            {
                try
                {
                    var claude = IntegrationServices.Claude;
                    var canRead = clones is not null && !claude.IsDemo;
                    var (system, user) = ReviewGuideText.Draft(scope, clones, canRead);
                    var request = new ClaudeRequest(system, user)
                    {
                        Feature = ClaudeFeature.Review,
                        Timeout = ClaudeRequest.ReviewTimeout,
                        Code = canRead ? new ClaudeCodeAccess(clones!, MaxTurns: 40, MaxBudgetUsd: 2.0) : null,
                    };
                    var result = await claude.RunAsync(request, CancellationToken.None);
                    if (result.Success && result.Text.Trim().Length > 0)
                    {
                        setText(result.Text.Trim());
                        setMessage("Draft ready. Read it, change what is wrong, then Save. Nothing is saved until you do.");
                    }
                    else
                    {
                        setMessage(result.Error == ClaudeErrorKind.AuthFailed ? ClaudeAuth.Hint : "Claude could not write a draft: " + (result.ErrorMessage ?? "no answer."));
                    }
                }
                catch (Exception ex)
                {
                    setMessage("Claude could not write a draft: " + ex.Message);
                }
                finally
                {
                    setDrafting(false);
                }
            });
        }

        var list = guides.Count == 0
            ? (Element)Kit.Muted("No guides yet.")
            : VStack(0, guides.Select(g => GuideRow(g, now, g.Scope.Equals(selected, StringComparison.OrdinalIgnoreCase), () => Open(g.Scope))).ToArray());

        var add = FlexRow(
                TextBox(scopeInput, setScopeInput, placeholderText: "acme or acme/api").Flex(grow: 1, shrink: 1, basis: 0).MinWidth(160)
                    .AutomationName("Organisation or repository for a new guide"),
                Button("Add guide", Add).IsEnabled(scopeInput.Trim().Length > 0))
            with { ColumnGap = 8 };

        Element editor = selected is null
            ? Empty()
            : VStack(8,
                Parts.Label(ReviewGuideScope.IsOrganisation(selected) ? "Every repository of " + selected : selected),
                TextBox(text, setText, placeholderText: "## Check in every change\n- …\n## Other repositories to check\n- …\n## Do not flag\n- …")
                    .AcceptsReturn().TextWrapping(TextWrapping.Wrap).FontFamily(Mono).FontSize(12).MinHeight(180).MaxHeight(420)
                    .AutomationName("Review guide for " + selected),
                FlexRow(
                    Button("Save", Save).AccentButton().IsEnabled(!drafting),
                    Button(drafting ? "Drafting…" : "Draft with Claude", Draft).IsEnabled(!drafting)
                        .ToolTip(clones is null
                            ? "No clones folder is set, so Claude writes a general skeleton."
                            : "Claude reads the local clones in " + clones + " and proposes a guide. You edit it before saving."),
                    Button("Close", () => { setSelected(null); setMessage(""); }).SubtleButton())
                    with { ColumnGap = 8, Wrap = FlexWrap.Wrap, RowGap = 8 },
                Kit.Muted(text.Length + " / " + ReviewGuideStore.MaxLength + " characters. Save an empty guide to remove it.").FontSize(12));

        var baseText = FindingsPrompts.SystemPrompt(FindingsAudience.Reviewer);
        Element basePrompt = showBase
            ? VStack(6,
                Kit.Muted("Every Claude review starts from this prompt. The pull request, the diff and your guides are added to it; an automatic "
                    + "review is written to the author instead of to you.").TextWrapping(),
                Border(ScrollView(TextBlock(baseText).FontFamily(Mono).FontSize(12).TextWrapping(TextWrapping.Wrap).IsTextSelectionEnabled()).MaxHeight(360))
                    .Padding(12).CornerRadius(4).Background(Theme.SubtleFill))
            : Empty();

        return Kit.SettingsCard("Review guides",
            "Your own notes for an organisation or a repository: what to check in every change, which other repositories depend on it, what not to "
            + "flag. They are added to every Claude review of that code, the automatic ones too. They stay in this app, so the author of a pull "
            + "request cannot change them.",
            list,
            add,
            editor,
            message.Length == 0 ? Empty() : Kit.Muted(message).TextWrapping(),
            Kit.Muted(clones is null
                ? "Set a clones folder under Data to let a review with code read your other repositories too."
                : "A review with code may also read every repository in " + clones + " (local copies; files with secrets are refused).").TextWrapping(),
            Button(showBase ? "Hide the base review prompt" : "Show the base review prompt", () => setShowBase(!showBase)).SubtleButton()
                .HAlign(HorizontalAlignment.Left).Margin(-12, 0, 0, 0),
            basePrompt);
    }

    private static Element GuideRow(ReviewGuide guide, DateTimeOffset now, bool open, Action onOpen)
    {
        // The first line that says something: headings are the same in every guide.
        var first = guide.Text.Split('\n').Select(l => l.Trim()).Where(l => !l.StartsWith('#')).Select(l => l.TrimStart('-', '*', ' ')).FirstOrDefault(l => l.Length > 0) ?? "";
        var content = Grid(
            columns: [GridSize.Star(), GridSize.Auto],
            rows: [GridSize.Auto],
            VStack(2,
                TextBlock((ReviewGuideScope.IsOrganisation(guide.Scope) ? guide.Scope + " (every repository)" : guide.Scope)).SemiBold()
                    .TextTrimming(TextTrimming.CharacterEllipsis),
                Kit.Muted(first).TextTrimming(TextTrimming.CharacterEllipsis)).Grid(column: 0),
            Kit.Muted(Age.Format(guide.UpdatedAt, now)).VAlign(VerticalAlignment.Center).Margin(8, 0, 0, 0).Grid(column: 1));

        // No inner padding, so the text lines up with the rest of the card.
        return Button(content, onOpen)
            .SubtleButton().Padding(0, 6, 0, 6)
            .HAlign(HorizontalAlignment.Stretch).HorizontalContentAlignment(HorizontalAlignment.Stretch)
            .Foreground(open ? Kit.Fg(Tone.Accent) : Theme.PrimaryText)
            .AutomationName("Edit the review guide for " + guide.Scope)
            .WithKey(guide.Scope);
    }
}
