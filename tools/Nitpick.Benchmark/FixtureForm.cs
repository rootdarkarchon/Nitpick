namespace Nitpick.Benchmark;

/// <summary>A borderless topmost window at an exact physical position that never takes the focus.</summary>
internal class FixtureForm : Form
{
    private const int WmDpiChanged = 0x02E0;
    private const int WsExNoActivate = 0x08000000;
    private const int WsExTopmost = 0x00000008;
    private const int WsExToolWindow = 0x00000080;

    private readonly Rectangle _bounds;

    internal FixtureForm(Rectangle bounds)
    {
        _bounds = bounds;
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        BackColor = Color.FromArgb(40, 40, 40);
        Bounds = bounds;
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams parameters = base.CreateParams;
            parameters.ExStyle |= WsExNoActivate | WsExTopmost | WsExToolWindow;
            return parameters;
        }
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        Bounds = _bounds;
    }

    /// <summary>Ignores DPI changes, so the window keeps its physical size.</summary>
    protected override void WndProc(ref Message m)
    {
        if (m.Msg != WmDpiChanged)
            base.WndProc(ref m);
    }
}
