using System;
using System.Collections.Generic;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;

namespace SourceGit.Views
{
    /// <summary>
    ///     Attached properties that bind controls to a customizable shortcut (see `Models.HotkeyCommands`):
    ///     - `Command`: sets the control's hot key.
    ///     - `Text`: shows the shortcut in a `TextBlock` or `Run`, or as a menu item's `InputGesture`.
    ///     - `Tip`: shows the shortcut as the control's tooltip.
    ///     They update automatically when the user changes the shortcut.
    /// </summary>
    public class HotkeyBinding : AvaloniaObject
    {
        public static readonly AttachedProperty<string> CommandProperty =
            AvaloniaProperty.RegisterAttached<HotkeyBinding, InputElement, string>("Command");

        public static readonly AttachedProperty<string> TextProperty =
            AvaloniaProperty.RegisterAttached<HotkeyBinding, AvaloniaObject, string>("Text");

        public static readonly AttachedProperty<string> TipProperty =
            AvaloniaProperty.RegisterAttached<HotkeyBinding, Control, string>("Tip");

        public static string GetCommand(InputElement elem) => elem.GetValue(CommandProperty);
        public static void SetCommand(InputElement elem, string value) => elem.SetValue(CommandProperty, value);

        public static string GetText(AvaloniaObject obj) => obj.GetValue(TextProperty);
        public static void SetText(AvaloniaObject obj, string value) => obj.SetValue(TextProperty, value);

        public static string GetTip(Control ctrl) => ctrl.GetValue(TipProperty);
        public static void SetTip(Control ctrl, string value) => ctrl.SetValue(TipProperty, value);

        static HotkeyBinding()
        {
            CommandProperty.Changed.AddClassHandler<InputElement>((elem, _) => Track(elem));
            TextProperty.Changed.AddClassHandler<AvaloniaObject>((obj, _) => Track(obj));
            TipProperty.Changed.AddClassHandler<Control>((ctrl, _) => Track(ctrl));
            Models.HotkeyCommands.Changed += RefreshAll;
        }

        private static void Track(AvaloniaObject obj)
        {
            Apply(obj);

            foreach (var weak in _tracked)
            {
                if (weak.TryGetTarget(out var target) && target == obj)
                    return;
            }

            _tracked.Add(new WeakReference<AvaloniaObject>(obj));
        }

        private static void RefreshAll()
        {
            _tracked.RemoveAll(weak => !weak.TryGetTarget(out _));
            foreach (var weak in _tracked)
            {
                if (weak.TryGetTarget(out var target))
                    Apply(target);
            }
        }

        private static void Apply(AvaloniaObject obj)
        {
            var command = obj.GetValue(CommandProperty);
            if (!string.IsNullOrEmpty(command) && obj is InputElement elem)
            {
                HotKeyManager.SetHotKey(elem, Models.HotkeyCommands.Get(command)?.ToGesture());
            }

            var text = obj.GetValue(TextProperty);
            if (!string.IsNullOrEmpty(text))
            {
                if (obj is TextBlock textBlock)
                    textBlock.Text = Models.HotkeyCommands.GetDisplayString(text);
                else if (obj is Run run)
                    run.Text = Models.HotkeyCommands.GetDisplayString(text);
                else if (obj is MenuItem menuItem)
                    menuItem.InputGesture = Models.HotkeyCommands.Get(text)?.ToGesture();
            }

            var tip = obj.GetValue(TipProperty);
            if (!string.IsNullOrEmpty(tip) && obj is Control ctrl)
                ToolTip.SetTip(ctrl, Models.HotkeyCommands.GetDisplayString(tip));
        }

        private static readonly List<WeakReference<AvaloniaObject>> _tracked = [];
    }
}
