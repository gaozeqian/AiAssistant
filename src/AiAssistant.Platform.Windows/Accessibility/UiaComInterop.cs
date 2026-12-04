using System.Runtime.InteropServices;

namespace AiAssistant.Platform.Windows.Accessibility;

/// <summary>
/// Hand-written client-side UI Automation interop (<c>UIAutomationClient.dll</c>). .NET ships no managed
/// UIA client, and the available NuGet clients target Windows-only frameworks, which the three-adapter
/// layout forbids. These declarations are metadata only, so the solution keeps building on macOS and
/// Linux; nothing here runs unless the host is Windows.
/// </summary>
/// <remarks>
/// Member order inside each interface is the COM vtable order. Members that are never called are still
/// declared with their slot in the right place — never reorder or remove one, only append after the last
/// slot that is actually used.
/// </remarks>
internal static class UiaCom
{
    /// <summary>COINIT_MULTITHREADED: the reader thread hosts no windows, so MTA is the cheap choice.</summary>
    internal const uint CoInitMultithreaded = 0x0;

    /// <summary>CLSCTX_INPROC_SERVER.</summary>
    internal const uint ClsCtxInProcServer = 0x1;

    /// <summary>Cocreate target for <c>IUIAutomation</c>.</summary>
    internal static readonly Guid ClsidCUiaAutomation = new("FF48DBA4-60EF-4201-AA87-54103EEF594E");
}

/// <summary>The property identifiers this adapter reads (UIAutomationClient.h).</summary>
internal static class UiaPropertyId
{
    internal const int ControlType = 30003;
    internal const int Name = 30005;
    internal const int IsPassword = 30019;
    internal const int ValueValue = 30045;
}

/// <summary>Control types whose name/value carries readable text (50000 + offset in the UIA enumeration).</summary>
internal static class UiaControlTypeId
{
    internal const int Button = 50000;
    internal const int CheckBox = 50002;
    internal const int ComboBox = 50003;
    internal const int Edit = 50004;
    internal const int Hyperlink = 50005;
    internal const int Image = 50006;
    internal const int ListItem = 50007;
    internal const int MenuItem = 50011;
    internal const int RadioButton = 50013;
    internal const int TabItem = 50019;
    internal const int Text = 50020;
    internal const int ToolTip = 50022;
    internal const int TreeItem = 50024;
    internal const int DataItem = 50029;
    internal const int Document = 50030;
    internal const int HeaderItem = 50035;
}

[ComImport]
[Guid("30CBE57D-D9D0-452A-AB13-7AC5AC4825EE")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IUiaAutomation
{
    void CompareElements();

    void CompareRuntimeIds();

    void GetRootElement();

    /// <summary>Slot 3: the UIA root for one top-level window.</summary>
    [PreserveSig]
    int ElementFromHandle(nint hwnd, out IUiaAutomationElement element);

    void ElementFromPoint();

    void GetFocusedElement();

    void GetRootElementBuildCache();

    void ElementFromHandleBuildCache();

    void ElementFromPointBuildCache();

    void GetFocusedElementBuildCache();

    void CreateTreeWalker();

    /// <summary>Slot 11: walks only control elements, which is exactly the visible text surface.</summary>
    [PreserveSig]
    int GetControlViewWalker(out IUiaAutomationTreeWalker walker);
}

[ComImport]
[Guid("D22108AA-8AC5-49A5-837B-37BBB3D7591E")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IUiaAutomationElement
{
    void SetFocus();

    void GetRuntimeId();

    void FindFirst();

    void FindAll();

    void FindFirstBuildCache();

    void FindAllBuildCache();

    void BuildUpdatedCache();

    /// <summary>Slot 7: reads one current property; unsupported ids come back as the UIA "not supported" marker.</summary>
    [PreserveSig]
    int GetCurrentPropertyValue(int propertyId, [MarshalAs(UnmanagedType.Struct)] out object value);
}

[ComImport]
[Guid("4042C624-389C-4AFC-A630-9DF854A541FC")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IUiaAutomationTreeWalker
{
    void GetParentElement();

    /// <summary>Slot 1.</summary>
    [PreserveSig]
    int GetFirstChildElement(IUiaAutomationElement element, out IUiaAutomationElement child);

    void GetLastChildElement();

    /// <summary>Slot 3.</summary>
    [PreserveSig]
    int GetNextSiblingElement(IUiaAutomationElement element, out IUiaAutomationElement sibling);
}
