namespace APIRelay.Desktop.ViewModels;

internal sealed class CodexModelEditor : ObservableObject
{
    private readonly Func<CodexCandidate, Task> save;
    private CodexCandidate current;
    private string context, input, output, defaultEffort;
    private string error = "";
    private bool updatingOptions;
    private int revision;
    private static TextCatalog T => TextCatalog.Current;

    public CodexModelEditor(CodexCandidate candidate, Func<CodexCandidate, Task> save)
    {
        this.save = save;
        current = candidate;
        context = candidate.ContextWindow?.ToString() ?? "";
        input = candidate.MaxInputTokens?.ToString() ?? "";
        output = candidate.MaxOutputTokens?.ToString() ?? "";
        defaultEffort = candidate.DefaultEffort?.ToWire() ?? "";
        Efforts = Enum.GetValues<ReasoningEffort>().Select(e => new EffortChoice(e, candidate.SupportedEfforts.Contains(e))).ToArray();
        foreach (var choice in Efforts) choice.PropertyChanged += (_, _) => EffortsChanged();
    }

    public string Context { get => context; set { if (Set(ref context, value)) SaveChanges(); } }
    public string Input { get => input; set { if (Set(ref input, value)) SaveChanges(); } }
    public string Output { get => output; set { if (Set(ref output, value)) SaveChanges(); } }
    public IReadOnlyList<EffortChoice> Efforts { get; }
    public IReadOnlyList<Choice> DefaultOptions => new[] { new Choice("", T["Auto"]) }.Concat(
        Efforts.Where(c => c.IsSelected).Select(c => new Choice(c.Label, c.Label))).ToArray();
    public string DefaultEffort
    {
        get => defaultEffort;
        set { if (!updatingOptions && value != null && Set(ref defaultEffort, value)) SaveChanges(); }
    }
    public string Error { get => error; private set => Set(ref error, value); }
    public void RefreshLanguage() => Raise(nameof(DefaultOptions));

    private void EffortsChanged()
    {
        updatingOptions = true;
        try
        {
            if (!DefaultOptions.Any(o => o.Value == defaultEffort)) defaultEffort = "";
            Raise(nameof(DefaultOptions));
            Raise(nameof(DefaultEffort));
        }
        finally { updatingOptions = false; }
        SaveChanges();
    }

    private async void SaveChanges()
    {
        var version = ++revision;
        if (!TryOptionalPositive(Context, out var window) || !TryOptionalPositive(Input, out var maxInput)
            || !TryOptionalPositive(Output, out var maxOutput)) { Error = T["InvalidNumber"]; return; }
        if (maxOutput >= window) { Error = T["OutputLimitExceedsContext"]; return; }
        var next = current.Clone();
        next.ContextIsManual |= window != current.ContextWindow;
        next.InputLimitIsManual |= maxInput != current.MaxInputTokens;
        next.OutputLimitIsManual |= maxOutput != current.MaxOutputTokens;
        next.ContextWindow = window;
        next.MaxInputTokens = maxInput;
        next.MaxOutputTokens = maxOutput;
        next.SupportedEfforts = Efforts.Where(c => c.IsSelected).Select(c => c.Value).ToList();
        next.DefaultEffort = ReasoningEfforts.TryParse(DefaultEffort, out var effort) ? effort : null;
        next.EffortsAreManual |= !current.SupportedEfforts.SequenceEqual(next.SupportedEfforts) || next.DefaultEffort != current.DefaultEffort;
        try
        {
            await save(next);
            current = next;
            if (version == revision) Error = "";
        }
        catch (Exception ex) { if (version == revision) Error = ex.Message; }
    }
}

internal sealed class EffortChoice(ReasoningEffort effort, bool enabled) : ObservableObject
{
    private bool selected = enabled;
    public ReasoningEffort Value { get; } = effort;
    public string Label => Value.ToWire();
    public bool IsSelected { get => selected; set => Set(ref selected, value); }
}
