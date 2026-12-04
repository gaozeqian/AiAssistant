namespace AiAssistant.Platform.Windows.Accessibility;

/// <summary>
/// Walks the UI Automation control view of one window and collects the text it publishes. Bounded on
/// every axis (nodes, depth, breadth, characters) because a page tree can hold thousands of elements and
/// every property read is a cross-process call.
/// </summary>
internal static class UiaTextWalker
{
    internal const int MaxNodes = 900;
    internal const int MaxDepth = 24;
    internal const int MaxChildrenPerNode = 256;

    /// <summary>Must run on a thread that has COM initialized; the caller owns that thread's lifetime.</summary>
    internal static string? Read(nint windowHandle, int maxCharacters)
    {
        if (windowHandle == 0 || maxCharacters <= 0)
        {
            return null;
        }

        var automation = TryCreateAutomation();
        if (automation is null)
        {
            return null;
        }

        if (automation.ElementFromHandle(windowHandle, out var root) != 0 || root is null)
        {
            return null;
        }

        if (automation.GetControlViewWalker(out var walker) != 0 || walker is null)
        {
            return null;
        }

        var accumulator = new TextAccumulator(maxCharacters);
        Visit(root, walker, accumulator, new WalkBudget(), depth: 0, inDocument: false);
        return accumulator.Build();
    }

    private static IUiaAutomation? TryCreateAutomation()
    {
        var result = Win32Native.CoCreateInstance(
            UiaCom.ClsidCUiaAutomation,
            nint.Zero,
            UiaCom.ClsCtxInProcServer,
            typeof(IUiaAutomation).GUID,
            out var instance);
        return result == 0 && instance is IUiaAutomation automation ? automation : null;
    }

    private static void Visit(
        IUiaAutomationElement element,
        IUiaAutomationTreeWalker walker,
        TextAccumulator accumulator,
        WalkBudget budget,
        int depth,
        bool inDocument)
    {
        if (accumulator.ShouldStop || budget.Nodes >= MaxNodes)
        {
            return;
        }

        budget.Nodes++;
        var controlType = ReadControlType(element);
        var isDocument = controlType == UiaControlTypeId.Document;
        AddText(element, controlType, accumulator, inDocument || isDocument);

        if (depth >= MaxDepth || accumulator.ShouldStop || walker.GetFirstChildElement(element, out var child) != 0)
        {
            return;
        }

        var childInDocument = inDocument || isDocument;
        var siblings = 0;
        while (child is not null &&
               siblings < MaxChildrenPerNode &&
               !accumulator.ShouldStop &&
               budget.Nodes < MaxNodes)
        {
            Visit(child, walker, accumulator, budget, depth + 1, childInDocument);
            siblings++;
            if (walker.GetNextSiblingElement(child, out var next) != 0)
            {
                return;
            }

            child = next;
        }
    }

    private static int ReadControlType(IUiaAutomationElement element) =>
        element.GetCurrentPropertyValue(UiaPropertyId.ControlType, out var typeValue) == 0 && typeValue is int controlType
            ? controlType
            : 0;

    private static void AddText(
        IUiaAutomationElement element,
        int controlType,
        TextAccumulator accumulator,
        bool inDocument)
    {
        if (!CarriesText(controlType))
        {
            return;
        }

        if (controlType == UiaControlTypeId.Edit)
        {
            if (element.GetCurrentPropertyValue(UiaPropertyId.IsPassword, out var passwordValue) == 0 &&
                passwordValue is true)
            {
                // Privacy boundary: a password edit publishes neither its value nor a readable name.
                return;
            }

            if (element.GetCurrentPropertyValue(UiaPropertyId.ValueValue, out var valueValue) == 0)
            {
                accumulator.Add(valueValue as string, inDocument);
            }
        }

        if (element.GetCurrentPropertyValue(UiaPropertyId.Name, out var nameValue) == 0)
        {
            accumulator.Add(nameValue as string, inDocument);
        }
    }

    /// <summary>Only element types whose name/value is real page text; panes and groups only add noise.</summary>
    private static bool CarriesText(int controlType) => controlType switch
    {
        UiaControlTypeId.Text or
            UiaControlTypeId.Button or
            UiaControlTypeId.CheckBox or
            UiaControlTypeId.ComboBox or
            UiaControlTypeId.Edit or
            UiaControlTypeId.Hyperlink or
            UiaControlTypeId.Image or
            UiaControlTypeId.ListItem or
            UiaControlTypeId.MenuItem or
            UiaControlTypeId.RadioButton or
            UiaControlTypeId.TabItem or
            UiaControlTypeId.ToolTip or
            UiaControlTypeId.TreeItem or
            UiaControlTypeId.DataItem or
            UiaControlTypeId.Document or
            UiaControlTypeId.HeaderItem => true,
        _ => false
    };

    /// <summary>
    /// Keeps document text apart from window chrome. In a browser the frame contributes the toolbar, tab
    /// strip and buttons while the page lives under the Document node; the document wins whenever it has
    /// content so the stored snippet describes the page, not the menu bar.
    /// </summary>
    private sealed class TextAccumulator(int maxCharacters)
    {
        private readonly AccessibilityTextBuilder _document = new(maxCharacters);
        private readonly AccessibilityTextBuilder _frame = new(maxCharacters);

        public bool ShouldStop => _document.IsFull || (_document.IsEmpty && _frame.IsFull);

        public void Add(string? text, bool inDocument)
        {
            if (inDocument)
            {
                _document.Add(text);
            }
            else
            {
                _frame.Add(text);
            }
        }

        public string? Build() => _document.Build() ?? _frame.Build();
    }

    private sealed class WalkBudget
    {
        public int Nodes { get; set; }
    }
}
