using ThermalLcd.Sensors;

namespace ThermalLcd.UI;

/// <summary>Browse all sensors with live values and pick one.</summary>
public sealed class SensorPickerForm : Form
{
    private readonly TextBox _filter = new() { Dock = DockStyle.Top, PlaceholderText = "Filter (e.g. temperature, gpu, fan)" };
    private readonly ListView _list = new()
    {
        Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, MultiSelect = false, HideSelection = false,
    };
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 1000 };

    public SensorReading? Selected { get; private set; }

    public SensorPickerForm()
    {
        Text = "Choose a sensor";
        Size = new Size(760, 560);
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = MaximizeBox = false;

        _list.Columns.Add("Hardware", 220);
        _list.Columns.Add("Sensor", 220);
        _list.Columns.Add("Type", 110);
        _list.Columns.Add("Value", 130);

        var ok = new Button { Text = "Add", DialogResult = DialogResult.OK, Width = 90 };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Width = 90 };
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, Height = 40, Padding = new Padding(4) };
        buttons.Controls.Add(cancel);
        buttons.Controls.Add(ok);
        AcceptButton = ok;
        CancelButton = cancel;

        Controls.Add(_list);
        Controls.Add(_filter);
        Controls.Add(buttons);
        Theme.Apply(this);

        _filter.TextChanged += (_, _) => Rebuild();
        _list.DoubleClick += (_, _) => { if (_list.SelectedItems.Count > 0) { DialogResult = DialogResult.OK; Close(); } };
        _timer.Tick += (_, _) => UpdateValues();
        FormClosing += (_, _) =>
        {
            Selected = _list.SelectedItems.Count > 0 ? SensorService.Instance.TryGet((string)_list.SelectedItems[0].Tag!) : null;
            if (DialogResult == DialogResult.OK && Selected == null) DialogResult = DialogResult.Cancel;
        };

        Rebuild();
        _timer.Start();
    }

    private void Rebuild()
    {
        var words = _filter.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var rows = SensorService.Instance.All
            .Where(r => words.All(w => $"{r.Hardware} {r.Name} {r.Type} {r.HardwareType}".Contains(w, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(r => r.Hardware).ThenBy(r => r.Type).ThenBy(r => r.Name);

        _list.BeginUpdate();
        _list.Items.Clear();
        foreach (var r in rows)
            _list.Items.Add(new ListViewItem([r.Hardware, r.Name, r.Type.ToString(), Format(r)]) { Tag = r.Id });
        _list.EndUpdate();

        if (_list.Items.Count == 0 && !SensorService.Instance.IsReady)
            _list.Items.Add(new ListViewItem(["Reading sensors…", "", "", ""]));
    }

    private void UpdateValues()
    {
        if (_list.Items.Count == 0 || _list.Items[0].Tag == null) { Rebuild(); return; }
        foreach (ListViewItem item in _list.Items)
            if (SensorService.Instance.TryGet((string)item.Tag!) is { } r)
                item.SubItems[3].Text = Format(r);
    }

    private static string Format(SensorReading r) => r.Value is float v ? $"{v:0.##}{r.Unit}" : "--";

    protected override void Dispose(bool disposing)
    {
        if (disposing) _timer.Dispose();
        base.Dispose(disposing);
    }
}
