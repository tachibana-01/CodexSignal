using System.Runtime.InteropServices;

namespace CodexSignal.Windows;

// UIAutomationClient's managed TextPattern does not expose the native TextEdit pattern.
internal static class ComposerTextEdit
{
    private const int TextEditPatternId = 10032;

    internal static bool FocusedEditorHasNoComposition(int[] expectedRuntimeId)
    {
        if (expectedRuntimeId.Length == 0) return false;
        IAutomation? automation = null;
        IAutomationElement? focused = null;
        ITextEditPattern? pattern = null;
        nint composition = 0, conversion = 0;
        try
        {
            automation = (IAutomation)new Automation8();
            if (automation.GetFocusedElement(out focused) != 0 || focused is null ||
                focused.GetRuntimeId(out var runtimeId) != 0 || runtimeId is null ||
                !runtimeId.AsSpan().SequenceEqual(expectedRuntimeId)) return false;

            Guid interfaceId = typeof(ITextEditPattern).GUID;
            if (focused.GetCurrentPatternAs(TextEditPatternId, in interfaceId, out pattern) != 0 || pattern is null)
                return false;
            return pattern.GetActiveComposition(out composition) == 0 && composition == 0 &&
                pattern.GetConversionTarget(out conversion) == 0 && conversion == 0;
        }
        catch (Exception error) when (error is COMException or InvalidCastException or MarshalDirectiveException or NotSupportedException)
        {
            return false;
        }
        finally
        {
            if (conversion != 0) Marshal.Release(conversion);
            if (composition != 0) Marshal.Release(composition);
            if (pattern is not null) Marshal.ReleaseComObject(pattern);
            if (focused is not null) Marshal.ReleaseComObject(focused);
            if (automation is not null) Marshal.ReleaseComObject(automation);
        }
    }

    // The ABI and the inherited method counts come from the Windows SDK's UIAutomationClient.h.
    [ComImport, Guid("e22ad333-b25f-460c-83d0-0581107395c9")]
    private class Automation8;

    [ComImport, Guid("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAutomation
    {
        void _VtblGap1_5(); // CompareElements through ElementFromPoint.
        [PreserveSig] int GetFocusedElement([MarshalAs(UnmanagedType.Interface)] out IAutomationElement? element);
    }

    [ComImport, Guid("d22108aa-8ac5-49a5-837b-37bbb3d7591e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAutomationElement
    {
        void _VtblGap1_1(); // SetFocus.
        [PreserveSig] int GetRuntimeId([MarshalAs(UnmanagedType.SafeArray, SafeArraySubType = VarEnum.VT_I4)] out int[]? runtimeId);
        void _VtblGap2_9(); // FindFirst through GetCachedPropertyValueEx.
        [PreserveSig] int GetCurrentPatternAs(int id, in Guid interfaceId,
            [MarshalAs(UnmanagedType.Interface)] out ITextEditPattern? pattern);
    }

    [ComImport, Guid("17e21576-996c-4870-99d9-bff323380c06"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITextEditPattern
    {
        void _VtblGap1_6(); // IUIAutomationTextPattern methods inherited by IUIAutomationTextEditPattern.
        [PreserveSig] int GetActiveComposition(out nint range);
        [PreserveSig] int GetConversionTarget(out nint range);
    }
}
