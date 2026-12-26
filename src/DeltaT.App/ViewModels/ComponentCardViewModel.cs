using CommunityToolkit.Mvvm.ComponentModel;
using DeltaT.Core.Monitoring;

namespace DeltaT.App.ViewModels;

public partial class ComponentCardViewModel : ObservableObject
{
    private const int SparkCapacity = 300; // ~10 min at 2 s
    private readonly Queue<double> _history = new(SparkCapacity + 1);

    public ComponentKind Kind { get; }
    public string Badge { get; }
    public string Name { get; }

    [ObservableProperty] private double _temp;
    [ObservableProperty] private bool _hasTemp;
    [ObservableProperty] private bool _showHealth;
    [ObservableProperty] private bool _missingReading;
    [ObservableProperty] private double _health;
    [ObservableProperty] private double _wearFraction;
    [ObservableProperty] private double _limit;
    [ObservableProperty] private double _rawFraction; // always °C-based, drives ring color
    [ObservableProperty] private string _unit = "°C";
    [ObservableProperty] private double _load;
    [ObservableProperty] private string _loadText = "";
    [ObservableProperty] private string _metaText = "";
    [ObservableProperty] private IReadOnlyList<double>? _spark;

    public ComponentCardViewModel(ComponentReading first)
    {
        Kind = first.Kind;
        Name = first.Name;
        Badge = first.Kind switch
        {
            ComponentKind.Cpu => "CPU",
            ComponentKind.GpuDiscrete => "GPU",
            ComponentKind.GpuIntegrated => "iGPU",
            ComponentKind.Storage => "SSD",
            ComponentKind.Battery => "BAT",
            ComponentKind.Ram => "RAM",
            _ => "SYS",
        };
        Limit = first.ThrottleLimitC ?? DefaultScaleC(first.Kind);
    }

    private static double DefaultScaleC(ComponentKind kind) => kind switch
    {
        ComponentKind.Storage => 90,  // NVMe throttle territory
        ComponentKind.Battery => 60,
        // DDR4/DDR5 modules report their own critical limit as 85 °C (and their high limit as 55).
        // Scaling a DIMM against a CPU's 100 would paint a module that is genuinely running hot
        // as comfortably mid-range.
        ComponentKind.Ram => 85,
        _ => 100,
    };

    // The raw rise-over-outside number used to live on each card, but it swings
    // with the seasons (silicon idles against a heat floor, so a cold day makes
    // the delta look alarming on a healthy machine). The scoring engine still
    // uses ambient - banded and floor-corrected - the dashboard just doesn't
    // show the uncorrected number anymore.
    public void Update(ComponentReading r, bool fahrenheit)
    {
        double Conv(double c) => fahrenheit ? c * 9 / 5 + 32 : c;
        Unit = fahrenheit ? "°F" : "°C";

        double limitC = r.ThrottleLimitC ?? DefaultScaleC(Kind);
        Limit = Math.Round(Conv(limitC), 1);

        HasTemp = r.TemperatureC.HasValue;
        if (r.TemperatureC is { } t)
        {
            Temp = Math.Round(Conv(t), 1);
            RawFraction = limitC > 0 ? t / limitC : 0;
            _history.Enqueue(t);
            while (_history.Count > SparkCapacity)
                _history.Dequeue();
            Spark = _history.ToArray();
        }

        else
        {
            _history.Clear();
            Spark = null;
        }

        ShowHealth = Kind == ComponentKind.Battery && !HasTemp && r.WearPercent.HasValue;
        MissingReading = !HasTemp && !ShowHealth;
        if (ShowHealth)
        {
            Health = 100 - r.WearPercent.GetValueOrDefault();
            WearFraction = (100 - Health) / 100;
        }

        Load = r.LoadPercent ?? 0;
        LoadText = r.LoadPercent is { } l ? $"{l:0}% load" : "";

        var meta = new List<string>(4);
        if (Kind is ComponentKind.Cpu or ComponentKind.GpuDiscrete)
        {
            string label = Kind == ComponentKind.Cpu ? "Fastest core" : "GPU clock";
            meta.Add(r.CoreClockMhz is > 0 and { } mhz ? $"{label} {mhz:0} MHz" : $"{label} --");
        }
        if (r.PowerW is { } p && p > 0.05) meta.Add($"{p:0.#} W");
        if (r.HotspotC is { } h) meta.Add($"hotspot {Conv(h):0}°");
        if (r.FanRpm is { } f) meta.Add($"{f:0} rpm");
        if (!ShowHealth && r.WearPercent is { } w) meta.Add($"wear {w:0.#}%");
        if (r.BatteryCycles is { } cyc) meta.Add($"{cyc:0} cycles");
        if (r.MemUsedGb is { } used && r.MemTotalGb is { } total) meta.Add($"{used:0.0} / {total:0} GB");
        if (r.IsThrottling) meta.Add("THROTTLING");
        MetaText = string.Join(" · ", meta);
    }
}
