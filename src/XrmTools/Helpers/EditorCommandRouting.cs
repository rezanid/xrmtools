#nullable enable
namespace XrmTools.Helpers;

using Microsoft.VisualStudio;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.Editor;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.TextManager.Interop;
using System;

internal static class EditorCommandRouting
{
    internal static IWpfTextView? GetActiveView()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (ServiceProvider.GlobalProvider.GetService(typeof(SVsTextManager)) is not IVsTextManager textManager ||
            ErrorHandler.Failed(textManager.GetActiveView(1, null, out var activeView)) || activeView is null ||
            ServiceProvider.GlobalProvider.GetService(typeof(SComponentModel)) is not IComponentModel components)
            return null;

        var view = components.GetService<IVsEditorAdaptersFactoryService>()?.GetWpfTextView(activeView);
        return view is { IsClosed: false } ? view : null;
    }

    internal static bool TryAttachKeyboardScope(ITextView view, Guid scope)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (!view.Properties.TryGetProperty(typeof(IVsTextView), out IVsTextView adapter) ||
            adapter is not IVsTextViewEx textView || ErrorHandler.Failed(textView.GetWindowFrame(out var frameObject)) ||
            frameObject is not IVsWindowFrame frame)
            return false;

        return ErrorHandler.Succeeded(frame.SetGuidProperty((int)__VSFPROPID.VSFPROPID_InheritKeyBindings, ref scope));
    }
}
