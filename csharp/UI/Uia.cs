using System;
using System.Runtime.InteropServices;

namespace OpenPixel.UI
{
    // Minimal hand-declared UI Automation COM interop (vtable order from UIAutomationClient.h).
    // Unused slots are placeholders so the used methods land on the right vtable index.
    internal static class Uia
    {
        public const int InvokePatternId = 10000;
        public const int ButtonControlTypeId = 50000;
        public const int ImageControlTypeId = 50006;
        private static readonly Guid ClsidCUIAutomation = new("ff48dba4-60ef-4201-aa87-54103eef594e");

        public static IUIAutomation Create() =>
            (IUIAutomation)Activator.CreateInstance(Type.GetTypeFromCLSID(ClsidCUIAutomation, true));

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT { public int left, top, right, bottom; }

        [ComImport, Guid("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IUIAutomation
        {
            void _CompareElements(); void _CompareRuntimeIds();
            IUIAutomationElement GetRootElement();
            IUIAutomationElement ElementFromHandle(IntPtr hwnd);
            void _ElementFromPoint();
            IUIAutomationElement GetFocusedElement();
            void _GetRootElementBuildCache();
            void _ElementFromHandleBuildCache(); void _ElementFromPointBuildCache(); void _GetFocusedElementBuildCache();
            void _CreateTreeWalker(); void _ControlViewWalker(); void _ContentViewWalker();
            IUIAutomationTreeWalker RawViewWalker();
        }

        [ComImport, Guid("d22108aa-8ac5-49a5-837b-37bbb3d7591e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IUIAutomationElement
        {
            void SetFocus(); void _GetRuntimeId(); void _FindFirst(); void _FindAll(); void _FindFirstBuildCache();
            void _FindAllBuildCache(); void _BuildUpdatedCache(); void _GetCurrentPropertyValue(); void _GetCurrentPropertyValueEx();
            void _GetCachedPropertyValue(); void _GetCachedPropertyValueEx(); void _GetCurrentPatternAs(); void _GetCachedPatternAs();
            [return: MarshalAs(UnmanagedType.IUnknown)] object GetCurrentPattern(int patternId);
            void _GetCachedPattern(); void _GetCachedParent(); void _GetCachedChildren();
            int CurrentProcessId();
            int CurrentControlType();
            [return: MarshalAs(UnmanagedType.BStr)] string CurrentLocalizedControlType();
            [return: MarshalAs(UnmanagedType.BStr)] string CurrentName();
            void _AcceleratorKey(); void _AccessKey(); void _HasKeyboardFocus(); void _IsKeyboardFocusable(); void _IsEnabled();
            [return: MarshalAs(UnmanagedType.BStr)] string CurrentAutomationId();
            [return: MarshalAs(UnmanagedType.BStr)] string CurrentClassName();
            void _HelpText(); void _Culture(); void _IsControlElement(); void _IsContentElement(); void _IsPassword();
            IntPtr CurrentNativeWindowHandle();
            void _ItemType(); void _IsOffscreen(); void _Orientation(); void _FrameworkId(); void _IsRequiredForForm(); void _ItemStatus();
            RECT CurrentBoundingRectangle();
        }

        [ComImport, Guid("4042c624-389c-4afc-a630-9df854a541fc"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IUIAutomationTreeWalker
        {
            IUIAutomationElement GetParentElement(IUIAutomationElement element);
            IUIAutomationElement GetFirstChildElement(IUIAutomationElement element);
            void _GetLastChildElement();
            IUIAutomationElement GetNextSiblingElement(IUIAutomationElement element);
        }

        [ComImport, Guid("fb377fbe-8ea6-46d5-9c73-6499642d3059"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IUIAutomationInvokePattern
        {
            void Invoke();
        }
    }
}
