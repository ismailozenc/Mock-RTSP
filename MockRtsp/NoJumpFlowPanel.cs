namespace MockRtsp;

/// <summary>
/// A scrolling panel that does not scroll by itself when a control inside it gets the focus.
/// WinForms normally scrolls the focused control into view, so clicking a camera's timeline (or
/// any button) while its panel was partly out of view made the whole list jump. It scrolls only
/// when asked (<see cref="ShowControl"/>, for a camera just added) or with its scroll bar and wheel.
/// </summary>
public sealed class NoJumpFlowPanel : FlowLayoutPanel
{
    private bool _scrollAllowed;

    /// <summary>Scrolls so that the control is in view.</summary>
    public void ShowControl(Control control)
    {
        _scrollAllowed = true;
        try
        {
            ScrollControlIntoView(control);
        }
        finally
        {
            _scrollAllowed = false;
        }
    }

    protected override Point ScrollToControl(Control activeControl) =>
        _scrollAllowed ? base.ScrollToControl(activeControl) : DisplayRectangle.Location;
}
