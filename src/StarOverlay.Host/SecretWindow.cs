using StarOverlay.Framework;

namespace StarOverlay.Host;

/// <summary>
/// The small window a secret setting (an API key) is typed in, opened by the in-game "입력하기" button. What is typed or pasted is shown as it is, so the
/// user can check it is whole. The box starts empty; "적용" with an empty box keeps the key as it is.
/// </summary>
internal sealed class SecretWindow : Form
{
    private readonly PluginSetting _setting;
    private readonly TextBox _text;

    public SecretWindow(Form owner, PluginSetting setting)
    {
        _setting = setting;
        Owner = owner;
        Text = setting.Label;
        Font = PromptTheme.Font;
        BackColor = PromptTheme.Panel;
        ForeColor = PromptTheme.Ink;
        StartPosition = FormStartPosition.CenterScreen;
        ShowInTaskbar = true;
        MinimizeBox = false;
        MaximizeBox = false;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        ClientSize = new Size(420, 112);

        var caption = new Label
        {
            Text = setting.Label,
            AutoSize = true,
            ForeColor = PromptTheme.Ink,
            BackColor = PromptTheme.Panel,
            Location = new Point(12, 10),
        };
        _text = new TextBox
        {
            BorderStyle = BorderStyle.FixedSingle,
            BackColor = PromptTheme.Field,
            ForeColor = PromptTheme.Ink,
            Font = PromptTheme.Font,
            Location = new Point(12, 34),
            Size = new Size(396, 24),
        };
        _text.KeyDown += (_, e) =>
        {
            if (e.KeyCode != Keys.Enter) return;
            e.SuppressKeyPress = true;
            Apply();
        };
        var apply = PromptTheme.FlatButton("적용", 72);
        apply.Location = new Point(12, 74);
        apply.Click += (_, _) => Apply();
        Controls.Add(caption);
        Controls.Add(_text);
        Controls.Add(apply);
    }

    /// <summary>True when this window is for <paramref name="setting"/>.</summary>
    public bool For(PluginSetting setting) => setting.PluginId == _setting.PluginId && setting.Key == _setting.Key;

    /// <summary>Shows the window above everything (the game too) and takes the keyboard.</summary>
    public void BringToTop()
    {
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        TopMost = true;
        Show();
        keybd_event(0x12, 0, 0, UIntPtr.Zero);
        SetForegroundWindow(Handle);
        keybd_event(0x12, 0, 2, UIntPtr.Zero);
        BringToFront();
        Activate();
        _text.Focus();
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr handle);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern void keybd_event(byte key, byte scan, uint flags, UIntPtr extra);

    private void Apply()
    {
        var next = _text.Text.Trim();
        _text.Clear();
        if (next.Length > 0) _setting.Write(next); // stored encrypted by the plugin host; the plugin hears the new key
        Close();
    }
}
