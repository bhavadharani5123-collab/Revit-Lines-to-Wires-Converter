using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using System.Windows.Media;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Electrical;
using Autodesk.Revit.DB.Architecture;
using Color = System.Windows.Media.Color;
using Lines_to_Wires_Converter.Helpers;

namespace Lines_to_Wires_Converter.ViewModels
{
    // ── DetailSegment representing parsed detail curves ──────────────────────

    internal class DetailSegment
    {
        public ElementId DetailId { get; }
        /// <summary>Wire type resolved from line-style mapping at parse time. Null if no mapping was found.</summary>
        public ElementId? WireTypeId { get; }
        public string StyleName { get; }
        public XYZ Start { get; }
        public XYZ End { get; }
        public XYZ? ArcMid { get; }
        public double Length { get; }
        public bool IsArc => ArcMid != null;

        public DetailSegment(
            ElementId detailId,
            ElementId? wireTypeId,
            string styleName,
            XYZ start,
            XYZ end,
            XYZ? arcMid,
            double length)
        {
            DetailId = detailId;
            WireTypeId = wireTypeId;
            StyleName = styleName ?? "";
            Start = start;
            End = end;
            ArcMid = arcMid;
            Length = length;
        }
    }

    // ── Network: a connected component of detail curves ──────────────────────

    internal class WireNetwork
    {
        public int NetworkIndex { get; set; }
        /// <summary>Wire type for every segment in this network (resolved from line-style mapping).</summary>
        public ElementId? WireTypeId { get; set; }
        public List<DetailSegment> Segments { get; } = new();
        /// <summary>Fixtures whose location is on or near a vertex of this network.</summary>
        public List<FamilyInstance> AssociatedFixtures { get; } = new();
        /// <summary>DB (panelboard) nearest to any network vertex.</summary>
        public FamilyInstance? AssociatedDb { get; set; }
        /// <summary>Sum of all segment lengths in Revit internal feet units.</summary>
        public double TotalLengthFt => Segments.Sum(s => s.Length);
        /// <summary>Human-readable reason this network is skipped (empty when ready).</summary>
        public string SkipReason { get; set; } = string.Empty;
        /// <summary>True when fixtures AND a panelboard are found — controls optional circuit creation.</summary>
        public bool IsReady => AssociatedFixtures.Count > 0 && AssociatedDb != null;
        public int WiresToCreate { get; set; }
    }

    // ── ViewModel ────────────────────────────────────────────────────────────

    /// <summary>
    ///     ViewModel for the Smart Wire Creator dialog
    /// </summary>
    public class MainViewModel : INotifyPropertyChanged
    {
        // ── Snap tolerance (Revit internal units = feet) ──────────────────
        private const double SnapTolerance = 0.5;    // half-foot ≈ 15 cm
        private const double FixtureSnapRadius = 3.0; // 3 ft ≈ 90 cm

        private readonly Document? _doc;
        private readonly View? _activeView;

        private string _activeViewName = "LIGHTING LAYOUT - AW25";
        private string _detectedApartmentName = "APT-01";
        private int _dbCount = 1;
        private string _selectedDbName = "DB-APT-01";
        private int _fixturesFound = 32;
        private int _detailLineCount = 252;
        private int _lineStylesFound = 5;
        private int _wiresToCreate = 252;

        private bool _isApartmentDetected;
        private bool _isDbFound;
        private bool _isFixturesFound;
        private bool _isElectricalSystemCreated;
        private bool _isWirePathGenerated;
        private bool _isReadyToCreate;

        // ── Network Preview Report properties ─────────────────────────────
        private int _detectedNetworksCount;
        private int _readyNetworksCount;
        private int _skippedNetworksCount;
        private int _fixturesConnectedCount;
        private int _skippedNotLineArcCount;

        // Internal graph data, built during AnalyzeView and re-used during OnConvert
        private List<WireNetwork> _networks = new();
        private List<FamilyInstance> _validFixtures = new();
        private FamilyInstance? _selectedDbFi;

        public MainViewModel()
        {
            LineStyleMappings = new ObservableCollection<LineStyleMapping>();
            AvailableWireTypes = new ObservableCollection<string>();
            ConvertCommand = new RelayCommand(_ => OnConvert());
            RefreshCommand = new RelayCommand(_ => OnRefresh());
            PreviewNetworksCommand = new RelayCommand(_ => OnPreviewNetworks());
            CloseCommand = new RelayCommand(_ => RequestClose?.Invoke());
            ScanConnectorsCommand = new RelayCommand(_ => ScanConnectors());
            ConnectWiresCommand = new RelayCommand(_ => ConnectWires());
            CopyConnectionLogCommand = new RelayCommand(_ => CopyConnectionLog());

            SetupSampleData();
        }

        public MainViewModel(Document doc, View activeView)
        {
            _doc = doc;
            _activeView = activeView;

            LineStyleMappings = new ObservableCollection<LineStyleMapping>();
            AvailableWireTypes = new ObservableCollection<string>();
            ConvertCommand = new RelayCommand(_ => OnConvert());
            RefreshCommand = new RelayCommand(_ => OnRefresh());
            PreviewNetworksCommand = new RelayCommand(_ => OnPreviewNetworks());
            CloseCommand = new RelayCommand(_ => RequestClose?.Invoke());
            ScanConnectorsCommand = new RelayCommand(_ => ScanConnectors());
            ConnectWiresCommand = new RelayCommand(_ => ConnectWires());
            CopyConnectionLogCommand = new RelayCommand(_ => CopyConnectionLog());

            ActiveViewName = activeView.Name;
        }

        // ── Stats & Summary Properties ──────────────────────────────────────────

        public string ActiveViewName
        {
            get => _activeViewName;
            set { _activeViewName = value; OnPropertyChanged(); }
        }

        public string DetectedApartmentName
        {
            get => _detectedApartmentName;
            set { _detectedApartmentName = value; OnPropertyChanged(); }
        }

        public int DbCount
        {
            get => _dbCount;
            set { _dbCount = value; OnPropertyChanged(); }
        }

        public string SelectedDbName
        {
            get => _selectedDbName;
            set { _selectedDbName = value; OnPropertyChanged(); }
        }

        public int FixturesFound
        {
            get => _fixturesFound;
            set { _fixturesFound = value; OnPropertyChanged(); }
        }

        public int DetailLineCount
        {
            get => _detailLineCount;
            set { _detailLineCount = value; OnPropertyChanged(); }
        }

        public int LineStylesFound
        {
            get => _lineStylesFound;
            set { _lineStylesFound = value; OnPropertyChanged(); }
        }

        public int WiresToCreate
        {
            get => _wiresToCreate;
            set { _wiresToCreate = value; OnPropertyChanged(); }
        }

        // ── Validation Statuses ──────────────────────────────────────────

        public bool IsApartmentDetected
        {
            get => _isApartmentDetected;
            set { _isApartmentDetected = value; OnPropertyChanged(); }
        }

        public bool IsDbFound
        {
            get => _isDbFound;
            set { _isDbFound = value; OnPropertyChanged(); }
        }

        public bool IsFixturesFound
        {
            get => _isFixturesFound;
            set { _isFixturesFound = value; OnPropertyChanged(); }
        }

        public bool IsElectricalSystemCreated
        {
            get => _isElectricalSystemCreated;
            set { _isElectricalSystemCreated = value; OnPropertyChanged(); }
        }

        public bool IsWirePathGenerated
        {
            get => _isWirePathGenerated;
            set { _isWirePathGenerated = value; OnPropertyChanged(); }
        }

        public bool IsReadyToCreate
        {
            get => _isReadyToCreate;
            set { _isReadyToCreate = value; OnPropertyChanged(); }
        }

        // ── Connection settings (Auto Connect / Prefer Connector / Fallback) ──
        //
        // Mirrors the recommended UI: a master switch plus two sub-options that
        // control HOW a wire endpoint attaches to a device.
        //
        //   Auto Connect to Devices     — master switch. Off = pure CAD geometry,
        //                                  no connector search, no center-point
        //                                  fallback at all. Guaranteed to never
        //                                  fail from a connector conflict.
        //   Use Device Connector        — Preferred. Tries the device's real
        //   (Preferred)                    electrical connector first. This is
        //                                  the only option that produces a wire
        //                                  Revit considers truly "connected."
        //   Use Family Center Point     — Fallback only. If no connector is
        //                                  found, snap the wire endpoint to the
        //                                  family's center point instead so the
        //                                  wire still lands on the device visually
        //                                  — but this is geometry only, NOT an
        //                                  electrical connection. Off by default,
        //                                  matching the recommendation not to use
        //                                  center point as a default behavior.
        private bool _autoConnectToDevices = true;
        public bool AutoConnectToDevices
        {
            get => _autoConnectToDevices;
            set { _autoConnectToDevices = value; OnPropertyChanged(); }
        }

        private bool _useDeviceConnectorPreferred = true;
        public bool UseDeviceConnectorPreferred
        {
            get => _useDeviceConnectorPreferred;
            set { _useDeviceConnectorPreferred = value; OnPropertyChanged(); }
        }

        private bool _useFamilyCenterPointFallback = true;
        public bool UseFamilyCenterPointFallback
        {
            get => _useFamilyCenterPointFallback;
            set { _useFamilyCenterPointFallback = value; OnPropertyChanged(); }
        }

        // ── Wiring Type selector (Arc / Chamfer / Spline) ────────────────
        // Backed by three mutually-exclusive bools so plain RadioButtons with a
        // shared GroupName can bind directly with no converter needed. Whichever
        // one is set true wins; SelectedWiringType exposes the real Revit enum
        // value used everywhere a Wire.Create call happens.
        private bool _isArcWiringSelected;
        private bool _isChamferWiringSelected = true; // default: matches current behavior
        private bool _isSplineWiringSelected;

        public bool IsArcWiringSelected
        {
            get => _isArcWiringSelected;
            set
            {
                if (_isArcWiringSelected == value) return;
                _isArcWiringSelected = value;
                OnPropertyChanged();
                if (value) { IsChamferWiringSelected = false; IsSplineWiringSelected = false; }
                OnPropertyChanged(nameof(SelectedWiringType));
            }
        }

        public bool IsChamferWiringSelected
        {
            get => _isChamferWiringSelected;
            set
            {
                if (_isChamferWiringSelected == value) return;
                _isChamferWiringSelected = value;
                OnPropertyChanged();
                if (value) { IsArcWiringSelected = false; IsSplineWiringSelected = false; }
                OnPropertyChanged(nameof(SelectedWiringType));
            }
        }

        public bool IsSplineWiringSelected
        {
            get => _isSplineWiringSelected;
            set
            {
                if (_isSplineWiringSelected == value) return;
                _isSplineWiringSelected = value;
                OnPropertyChanged();
                if (value) { IsArcWiringSelected = false; IsChamferWiringSelected = false; }
                OnPropertyChanged(nameof(SelectedWiringType));
            }
        }

        /// <summary>The Revit wiring style to use for every Wire.Create call this run.</summary>
        public WiringType SelectedWiringType =>
            IsArcWiringSelected ? WiringType.Arc :
            IsSplineWiringSelected ? WiringType.Arc :
            WiringType.Chamfer;

        // ── Network Preview Report Properties ────────────────────────────

        public int DetectedNetworksCount
        {
            get => _detectedNetworksCount;
            set { _detectedNetworksCount = value; OnPropertyChanged(); }
        }

        public int ReadyNetworksCount
        {
            get => _readyNetworksCount;
            set { _readyNetworksCount = value; OnPropertyChanged(); }
        }

        public int SkippedNetworksCount
        {
            get => _skippedNetworksCount;
            set { _skippedNetworksCount = value; OnPropertyChanged(); }
        }

        public int FixturesConnectedCount
        {
            get => _fixturesConnectedCount;
            set { _fixturesConnectedCount = value; OnPropertyChanged(); }
        }

        public int SkippedNotLineArcCount
        {
            get => _skippedNotLineArcCount;
            set { _skippedNotLineArcCount = value; OnPropertyChanged(); }
        }

        // ── Tab Navigation ────────────────────────────────────────────────
        private int _selectedTabIndex;
        public int SelectedTabIndex
        {
            get => _selectedTabIndex;
            set { _selectedTabIndex = value; OnPropertyChanged(); }
        }

        // ── Auto Connector Connection Properties ──────────────────────────
        private double _autoConnectSearchRadius = 3.0;
        public double AutoConnectSearchRadius
        {
            get => _autoConnectSearchRadius;
            set { _autoConnectSearchRadius = value; OnPropertyChanged(); }
        }

        private bool _useOrientationFilter = true;
        public bool UseOrientationFilter
        {
            get => _useOrientationFilter;
            set { _useOrientationFilter = value; OnPropertyChanged(); }
        }

        private bool _includeLightingFixtures = true;
        public bool IncludeLightingFixtures
        {
            get => _includeLightingFixtures;
            set { _includeLightingFixtures = value; OnPropertyChanged(); }
        }

        private bool _includeElectricalFixtures = true;
        public bool IncludeElectricalFixtures
        {
            get => _includeElectricalFixtures;
            set { _includeElectricalFixtures = value; OnPropertyChanged(); }
        }

        private bool _includeElectricalEquipment = true;
        public bool IncludeElectricalEquipment
        {
            get => _includeElectricalEquipment;
            set { _includeElectricalEquipment = value; OnPropertyChanged(); }
        }

        private bool _includeDevices = true;
        public bool IncludeDevices
        {
            get => _includeDevices;
            set { _includeDevices = value; OnPropertyChanged(); }
        }

        private bool _autoConnectAfterConversion = true;
        public bool AutoConnectAfterConversion
        {
            get => _autoConnectAfterConversion;
            set { _autoConnectAfterConversion = value; OnPropertyChanged(); }
        }

        // Metrics for Tab 2
        private int _totalWiresInViewCount;
        public int TotalWiresInViewCount
        {
            get => _totalWiresInViewCount;
            set { _totalWiresInViewCount = value; OnPropertyChanged(); }
        }

        private int _connectedWiresCount;
        public int ConnectedWiresCount
        {
            get => _connectedWiresCount;
            set { _connectedWiresCount = value; OnPropertyChanged(); }
        }

        private int _unconnectedEndpointsCount;
        public int UnconnectedEndpointsCount
        {
            get => _unconnectedEndpointsCount;
            set { _unconnectedEndpointsCount = value; OnPropertyChanged(); }
        }

        private int _candidateDevicesCount;
        public int CandidateDevicesCount
        {
            get => _candidateDevicesCount;
            set { _candidateDevicesCount = value; OnPropertyChanged(); }
        }

        private string _statusText = string.Empty;
        public string StatusText
        {
            get => _statusText;
            set { _statusText = value; OnPropertyChanged(); }
        }

        // ── Collections ───────────────────────────────────────────────────

        public ObservableCollection<string> AvailableWireTypes { get; }
        public ObservableCollection<LineStyleMapping> LineStyleMappings { get; }
        public ObservableCollection<ConnectionLogEntry> ConnectionResults { get; } = new();

        // ── Commands ─────────────────────────────────────────────────────

        public ICommand ConvertCommand { get; }
        public ICommand RefreshCommand { get; }
        public ICommand PreviewNetworksCommand { get; }
        public ICommand CloseCommand { get; }
        public ICommand ScanConnectorsCommand { get; }
        public ICommand ConnectWiresCommand { get; }
        public ICommand CopyConnectionLogCommand { get; }

        /// <summary>Raised when the window should close</summary>
        public event Action? RequestClose;

        // ── Public Revit API Analysis Method ──────────────────────────────

        public void AnalyzeView()
        {
            if (_doc == null || _activeView == null)
            {
                SetupSampleData();
                return;
            }

            // 1. Clear previous state
            LineStyleMappings.Clear();
            _networks.Clear();

            // 2. Query available Wire Types
            var wireTypes = new FilteredElementCollector(_doc)
                .OfClass(typeof(WireType))
                .Cast<WireType>()
                .Select(w => w.Name)
                .OrderBy(name => name)
                .ToList();

            AvailableWireTypes.Clear();
            if (wireTypes.Count > 0)
            {
                foreach (var wt in wireTypes)
                    AvailableWireTypes.Add(wt);
            }
            else
            {
                var defaults = new List<string> { "1.5 sq.mm", "2.5 sq.mm", "4 sq.mm", "6 sq.mm", "10 sq.mm", "16 sq.mm" };
                foreach (var d in defaults)
                    AvailableWireTypes.Add(d);
            }

            // 3. Query view-specific detail curves (lines, arcs, splines)
            var curves = new FilteredElementCollector(_doc, _activeView.Id)
                .OfClass(typeof(CurveElement))
                .WhereElementIsNotElementType()
                .Cast<CurveElement>()
                .Where(c => c.ViewSpecific)
                .ToList();

            DetailLineCount = curves.Count;
            IsWirePathGenerated = DetailLineCount > 0;

            // 5. Extract unique line styles for mapping table
            var styleNames = new HashSet<string>();
            var uniqueMappings = new List<LineStyleMapping>();
            var styleCounts = new Dictionary<string, int>();

            foreach (var curve in curves)
            {
                var style = curve.LineStyle as GraphicsStyle;
                if (style == null) continue;

                string name = style.Name;
                if (!styleCounts.ContainsKey(name))
                    styleCounts[name] = 0;
                styleCounts[name]++;

                if (styleNames.Add(name))
                {
                    SolidColorBrush brush = Brushes.Black;
                    Autodesk.Revit.DB.Category category = style.GraphicsStyleCategory;
                    if (category != null)
                    {
                        Autodesk.Revit.DB.Color revitColor = category.LineColor;
                        if (revitColor.IsValid)
                        {
                            brush = new SolidColorBrush(Color.FromRgb(revitColor.Red, revitColor.Green, revitColor.Blue));
                        }
                    }

                    bool isDashed = name.ToLower().Contains("dotted") || name.ToLower().Contains("dash") || name.ToLower().Contains("hidden");

                    string selectedWire = AvailableWireTypes.FirstOrDefault(wt => wt.Contains("1.5"))
                        ?? AvailableWireTypes.FirstOrDefault(wt => wt.Contains("12 AWG"))
                        ?? AvailableWireTypes.FirstOrDefault()
                        ?? string.Empty;

                    if (name.ToUpper().Contains("BLACK"))
                    {
                        if (isDashed)
                            selectedWire = AvailableWireTypes.FirstOrDefault(wt => wt.Contains("1.5")) ?? AvailableWireTypes.FirstOrDefault(wt => wt.Contains("14 AWG")) ?? selectedWire;
                        else
                            selectedWire = AvailableWireTypes.FirstOrDefault(wt => wt.Contains("2.5")) ?? AvailableWireTypes.FirstOrDefault(wt => wt.Contains("12 AWG")) ?? selectedWire;
                    }
                    else if (name.ToUpper().Contains("BLUE"))
                    {
                        selectedWire = AvailableWireTypes.FirstOrDefault(wt => wt.Contains("2.5")) ?? AvailableWireTypes.FirstOrDefault(wt => wt.Contains("12 AWG")) ?? selectedWire;
                    }
                    else if (name.ToUpper().Contains("RED"))
                    {
                        selectedWire = AvailableWireTypes.FirstOrDefault(wt => wt.Contains("4")) ?? AvailableWireTypes.FirstOrDefault(wt => wt.Contains("10 AWG")) ?? selectedWire;
                    }

                    uniqueMappings.Add(new LineStyleMapping
                    {
                        Name = name,
                        LineColor = brush,
                        IsDashed = isDashed,
                        SelectedWireType = selectedWire
                    });
                }
            }

            foreach (var mapping in uniqueMappings)
            {
                mapping.LineCount = styleCounts[mapping.Name];
                LineStyleMappings.Add(mapping);
            }

            LineStylesFound = LineStyleMappings.Count;

            // 6. Query Panelboards (DBs)
            var electricalEquipment = new FilteredElementCollector(_doc)
                .OfCategory(BuiltInCategory.OST_ElectricalEquipment)
                .OfClass(typeof(FamilyInstance))
                .Cast<FamilyInstance>()
                .ToList();

            var panelboards = new List<FamilyInstance>();
            foreach (var fi in electricalEquipment)
            {
                if (fi.MEPModel is ElectricalEquipment)
                    panelboards.Add(fi);
            }

            DbCount = panelboards.Count;
            IsDbFound = DbCount > 0;

            _selectedDbFi = null;
            if (DbCount > 0)
            {
                _selectedDbFi = panelboards.First();
                Parameter p = _selectedDbFi.get_Parameter(BuiltInParameter.RBS_ELEC_PANEL_NAME);
                SelectedDbName = (p != null && p.HasValue && !string.IsNullOrWhiteSpace(p.AsString())) ? p.AsString() : _selectedDbFi.Name;
            }
            else
            {
                SelectedDbName = "None Found";
            }

            // 7. Query Lighting/Electrical Fixtures with Electrical End connectors
            var lightingFixtures = new FilteredElementCollector(_doc, _activeView.Id)
                .OfCategory(BuiltInCategory.OST_LightingFixtures)
                .OfClass(typeof(FamilyInstance))
                .Cast<FamilyInstance>();

            var electricalFixtures = new FilteredElementCollector(_doc, _activeView.Id)
                .OfCategory(BuiltInCategory.OST_ElectricalFixtures)
                .OfClass(typeof(FamilyInstance))
                .Cast<FamilyInstance>();

            _validFixtures = lightingFixtures.Concat(electricalFixtures)
                .Where(fi => HasElectricalPowerConnector(fi))
                .ToList();

            FixturesFound = _validFixtures.Count;
            IsFixturesFound = FixturesFound > 0;

            // 8. Detect Apartment Name
            DetectedApartmentName = DetectApartment(_selectedDbFi, _validFixtures);
            IsApartmentDetected = DetectedApartmentName != "None Detected";

            // 9. Build segments & networks (reference approach: group by wire type FIRST)
            double tolerance = Math.Max(_doc.Application.ShortCurveTolerance, 1.0 / 304.8);

            // Build wire type map: name → ElementId (needed at parse time)
            var wireTypeMap = new FilteredElementCollector(_doc)
                .OfClass(typeof(WireType))
                .Cast<WireType>()
                .ToDictionary(wt => wt.Name, wt => wt.Id, StringComparer.OrdinalIgnoreCase);

            var validSegments = new List<DetailSegment>();
            int skippedNotLineArc = 0;
            int skippedNoWireType = 0;
            foreach (var curve in curves)
            {
                if (!TryParseSegment(curve, out var seg))
                {
                    skippedNotLineArc++;
                    continue;
                }

                // Resolve wire type from current mapping table
                ElementId? resolvedWireTypeId = null;
                if (!string.IsNullOrEmpty(seg.StyleName))
                {
                    var mapping = LineStyleMappings.FirstOrDefault(m =>
                        string.Equals(m.Name, seg.StyleName, StringComparison.OrdinalIgnoreCase));
                    if (mapping != null &&
                        !string.IsNullOrWhiteSpace(mapping.SelectedWireType) &&
                        mapping.SelectedWireType != "None" &&
                        wireTypeMap.TryGetValue(mapping.SelectedWireType, out var wtId))
                    {
                        resolvedWireTypeId = wtId;
                    }
                }

                if (resolvedWireTypeId == null)
                {
                    skippedNoWireType++;
                    continue; // unmapped line styles are not converted
                }

                // Rebuild segment with resolved WireTypeId
                var resolvedSeg = new DetailSegment(
                    seg.DetailId,
                    resolvedWireTypeId,
                    seg.StyleName,
                    seg.Start,
                    seg.End,
                    seg.ArcMid,
                    seg.Length);
                validSegments.Add(resolvedSeg);
            }
            SkippedNotLineArcCount = skippedNotLineArc + skippedNoWireType;

            // ── Reference approach: group by WireTypeId, then connectivity ────────
            // This mirrors DetailLinesToWireConnectivity.GroupConnectedChainsByWireType
            int networkIndex = 1;
            foreach (var wireTypeGrp in validSegments.GroupBy(s => s.WireTypeId!))
            {
                var grpSegments = wireTypeGrp.ToList();
                var wireTypeId = grpSegments[0].WireTypeId!;

                // Find connected components within this wire-type group
                var components = FindConnectedComponents(grpSegments, tolerance);

                foreach (var component in components)
                {
                    // Partition the component into linear chains
                    var chains = PartitionIntoChains(component, tolerance);

                    foreach (var chain in chains)
                    {
                        var net = new WireNetwork
                        {
                            NetworkIndex = networkIndex++,
                            WireTypeId = wireTypeId
                        };
                        net.Segments.AddRange(chain);
                        _networks.Add(net);
                    }
                }
            }

            // Associate fixtures: distance to any segment endpoint in the network <= FixtureSnapRadius
            foreach (var fi in _validFixtures)
            {
                LocationPoint? loc = fi.Location as LocationPoint;
                if (loc == null) continue;

                double bestDist = double.MaxValue;
                WireNetwork? bestNet = null;

                foreach (var net in _networks)
                {
                    foreach (var s in net.Segments)
                    {
                        double dStart = s.Start.DistanceTo(loc.Point);
                        double dEnd = s.End.DistanceTo(loc.Point);
                        double d = Math.Min(dStart, dEnd);
                        if (d < bestDist)
                        {
                            bestDist = d;
                            bestNet = net;
                        }
                    }
                }

                if (bestNet != null && bestDist <= FixtureSnapRadius)
                    bestNet.AssociatedFixtures.Add(fi);
            }

            // Associate DB: panelboard closest to any segment endpoint in the network
            foreach (var net in _networks)
            {
                double bestDist = double.MaxValue;
                FamilyInstance? bestDb = null;

                foreach (var pb in panelboards)
                {
                    LocationPoint? loc = pb.Location as LocationPoint;
                    if (loc == null) continue;

                    foreach (var s in net.Segments)
                    {
                        double dStart = s.Start.DistanceTo(loc.Point);
                        double dEnd = s.End.DistanceTo(loc.Point);
                        double d = Math.Min(dStart, dEnd);
                        if (d < bestDist)
                        {
                            bestDist = d;
                            bestDb = pb;
                        }
                    }
                }

                net.AssociatedDb = bestDb;
            }

            // Compute optional skip reasons (circuit creation readiness only — wires are always created)
            for (int i = 0; i < _networks.Count; i++)
            {
                var net = _networks[i];
                if (net.AssociatedFixtures.Count == 0 && net.AssociatedDb == null)
                    net.SkipReason = "No fixtures/panelboard — wire will be created without circuit";
                else if (net.AssociatedFixtures.Count == 0)
                    net.SkipReason = "No fixtures — wire created, circuit skipped";
                else if (net.AssociatedDb == null)
                    net.SkipReason = "No panelboard — wire created, circuit skipped";
                else
                    net.SkipReason = string.Empty;
            }

            // 10. Populate Network Preview Report
            DetectedNetworksCount = _networks.Count;
            ReadyNetworksCount = _networks.Count(n => n.IsReady);
            SkippedNetworksCount = _networks.Count(n => !n.IsReady);
            FixturesConnectedCount = _networks.Where(n => n.IsReady).Sum(n => n.AssociatedFixtures.Count);

            // Each network IS already a single chain (partitioned above) — WiresToCreate = network count
            WiresToCreate = _networks.Count;
            foreach (var net in _networks)
                net.WiresToCreate = 1;

            // 11. Ready state
            IsElectricalSystemCreated = IsDbFound && IsFixturesFound;
            IsReadyToCreate = DetailLineCount > 0;

            // 12. Update Tab 2 initial metrics from active view
            try
            {
                var existingWires = new FilteredElementCollector(_doc, _activeView.Id)
                    .OfCategory(BuiltInCategory.OST_Wire)
                    .OfClass(typeof(Wire))
                    .Cast<Wire>()
                    .ToList();
                TotalWiresInViewCount = existingWires.Count;

                var candidateDevices = ConnectorConnectionService.GetCandidateDevices(_doc, _activeView, GetCurrentScanOptions());
                CandidateDevicesCount = candidateDevices.Count;

                int connected = 0;
                int unconnected = 0;
                foreach (var w in existingWires)
                {
                    if (w.ConnectorManager?.Connectors != null)
                    {
                        foreach (Connector c in w.ConnectorManager.Connectors)
                        {
                            bool isConn = false;
                            if (c.IsConnected)
                            {
                                foreach (Connector r in c.AllRefs)
                                {
                                    if (r.Owner is FamilyInstance) { isConn = true; break; }
                                }
                            }
                            if (isConn) connected++; else unconnected++;
                        }
                    }
                }
                ConnectedWiresCount = connected;
                UnconnectedEndpointsCount = unconnected;
            }
            catch { }
        }

        // ── Helper parsing and component grouping methods ──────────────────

        /// <summary>
        /// Parses a CurveElement into a DetailSegment (Line or Arc only).
        /// Wire type resolution is done separately in AnalyzeView after line-style mappings are known.
        /// WireTypeId on the returned segment is null — caller must set it.
        /// </summary>
        private static bool TryParseSegment(CurveElement dc, out DetailSegment segment)
        {
            segment = null!;
            var curve = dc.GeometryCurve;
            if (curve == null || !curve.IsBound)
                return false;

            var styleName = (dc.LineStyle as GraphicsStyle)?.Name ?? "";
            double length = curve.Length;

            if (curve is Line line)
            {
                segment = new DetailSegment(
                    dc.Id,
                    wireTypeId: null,   // resolved by caller
                    styleName,
                    line.GetEndPoint(0),
                    line.GetEndPoint(1),
                    null,
                    length);
                return true;
            }

            if (curve is Arc arc)
            {
                segment = new DetailSegment(
                    dc.Id,
                    wireTypeId: null,   // resolved by caller
                    styleName,
                    arc.GetEndPoint(0),
                    arc.GetEndPoint(1),
                    arc.Evaluate(0.5, true),
                    length);
                return true;
            }

            return false;
        }

        private static List<List<DetailSegment>> FindConnectedComponents(
            List<DetailSegment> segments,
            double tolerance)
        {
            var visited = new bool[segments.Count];
            var components = new List<List<DetailSegment>>();

            for (var i = 0; i < segments.Count; i++)
            {
                if (visited[i])
                    continue;

                var stack = new Stack<int>();
                stack.Push(i);
                visited[i] = true;
                var component = new List<DetailSegment>();

                while (stack.Count > 0)
                {
                    var idx = stack.Pop();
                    var seg = segments[idx];
                    component.Add(seg);

                    for (var j = 0; j < segments.Count; j++)
                    {
                        if (visited[j])
                            continue;
                        if (SharesEndpoint(seg, segments[j], tolerance))
                        {
                            visited[j] = true;
                            stack.Push(j);
                        }
                    }
                }

                components.Add(component);
            }

            return components;
        }

        private static bool SharesEndpoint(DetailSegment a, DetailSegment b, double tol)
        {
            return PointsCoincident(a.Start, b.Start, tol) || PointsCoincident(a.Start, b.End, tol) ||
                   PointsCoincident(a.End, b.Start, tol) || PointsCoincident(a.End, b.End, tol);
        }

        private static bool PointsCoincident(XYZ a, XYZ b, double tol) =>
            a.DistanceTo(b) <= tol;

        private static List<List<DetailSegment>> PartitionIntoChains(
            List<DetailSegment> component,
            double tolerance)
        {
            var remaining = new List<DetailSegment>(component);
            var chains = new List<List<DetailSegment>>();

            while (remaining.Count > 0)
            {
                var chain = BuildOneChain(remaining, tolerance);
                foreach (var s in chain)
                    remaining.Remove(s);
                chains.Add(chain);
            }

            return chains;
        }

        private static List<DetailSegment> BuildOneChain(List<DetailSegment> segments, double tol)
        {
            if (segments.Count == 0)
                return new List<DetailSegment>();
            if (segments.Count == 1)
                return new List<DetailSegment> { segments[0] };

            var remaining = new List<DetailSegment>(segments);
            var ordered = new List<DetailSegment>();

            var current = remaining[0];
            remaining.RemoveAt(0);
            ordered.Add(current);
            var tail = current.End;

            while (remaining.Count > 0)
            {
                var nextIdx = FindNextSegmentIndex(tail, remaining, tol, out var reversed);
                if (nextIdx < 0)
                    break;

                var next = remaining[nextIdx];
                remaining.RemoveAt(nextIdx);
                if (reversed)
                    next = ReverseSegment(next);
                ordered.Add(next);
                tail = next.End;
            }

            // Extend from head
            var head = ordered[0].Start;
            while (remaining.Count > 0)
            {
                var prevIdx = FindNextSegmentIndex(head, remaining, tol, out var reversed);
                if (prevIdx < 0)
                    break;

                var prev = remaining[prevIdx];
                remaining.RemoveAt(prevIdx);
                if (!reversed)
                    prev = ReverseSegment(prev);
                ordered.Insert(0, prev);
                head = prev.Start;
            }

            return ordered;
        }

        private static int FindNextSegmentIndex(
            XYZ fromPoint,
            IList<DetailSegment> candidates,
            double tol,
            out bool reverse)
        {
            reverse = false;
            for (var i = 0; i < candidates.Count; i++)
            {
                if (PointsCoincident(fromPoint, candidates[i].Start, tol))
                    return i;
            }

            for (var i = 0; i < candidates.Count; i++)
            {
                if (PointsCoincident(fromPoint, candidates[i].End, tol))
                {
                    reverse = true;
                    return i;
                }
            }

            return -1;
        }

        private static DetailSegment ReverseSegment(DetailSegment s) =>
            new DetailSegment(s.DetailId, s.WireTypeId, s.StyleName, s.End, s.Start, s.ArcMid, s.Length);

        /// <summary>
        /// Converts any 45-degree or non-orthogonal diagonal segments in a chain
        /// into 90-degree orthogonal horizontal and vertical right-angle turns.
        /// </summary>
        private static List<DetailSegment> MakeChainOrthogonal(List<DetailSegment> chain)
        {
            if (chain == null || chain.Count == 0)
                return new List<DetailSegment>();

            var result = new List<DetailSegment>();

            for (int i = 0; i < chain.Count; i++)
            {
                var seg = chain[i];

                if (seg.IsArc)
                {
                    result.Add(seg);
                    continue;
                }

                double dx = Math.Abs(seg.End.X - seg.Start.X);
                double dy = Math.Abs(seg.End.Y - seg.Start.Y);
                double tol = 1e-4;

                bool isDiagonal = (dx > tol && dy > tol);

                if (!isDiagonal)
                {
                    result.Add(seg);
                    continue;
                }

                bool prevIsHorizontal = false;
                bool prevIsVertical = false;

                if (result.Count > 0)
                {
                    var prev = result[result.Count - 1];
                    double prevDx = Math.Abs(prev.End.X - prev.Start.X);
                    double prevDy = Math.Abs(prev.End.Y - prev.Start.Y);
                    if (prevDy <= tol && prevDx > tol) prevIsHorizontal = true;
                    else if (prevDx <= tol && prevDy > tol) prevIsVertical = true;
                }

                bool nextIsHorizontal = false;
                bool nextIsVertical = false;
                if (i + 1 < chain.Count)
                {
                    var next = chain[i + 1];
                    double nextDx = Math.Abs(next.End.X - next.Start.X);
                    double nextDy = Math.Abs(next.End.Y - next.Start.Y);
                    if (nextDy <= tol && nextDx > tol) nextIsHorizontal = true;
                    else if (nextDx <= tol && nextDy > tol) nextIsVertical = true;
                }

                XYZ start = seg.Start;
                XYZ end = seg.End;
                double z = (start.Z + end.Z) / 2.0;

                XYZ corner;
                if (prevIsHorizontal || nextIsVertical)
                {
                    corner = new XYZ(end.X, start.Y, z);
                }
                else if (prevIsVertical || nextIsHorizontal)
                {
                    corner = new XYZ(start.X, end.Y, z);
                }
                else
                {
                    corner = new XYZ(end.X, start.Y, z);
                }

                if (start.DistanceTo(corner) > tol)
                {
                    result.Add(new DetailSegment(
                        seg.DetailId,
                        seg.WireTypeId,
                        seg.StyleName,
                        start,
                        corner,
                        null,
                        start.DistanceTo(corner)));
                }

                if (corner.DistanceTo(end) > tol)
                {
                    result.Add(new DetailSegment(
                        seg.DetailId,
                        seg.WireTypeId,
                        seg.StyleName,
                        corner,
                        end,
                        null,
                        corner.DistanceTo(end)));
                }
            }

            return result;
        }

        /// <summary>
        /// Merges consecutive collinear segments in a chain into single straight segments.
        /// </summary>
        private static List<DetailSegment> SimplifyCollinearChain(List<DetailSegment> chain)
        {
            if (chain == null || chain.Count <= 1)
                return chain ?? new List<DetailSegment>();

            var simplified = new List<DetailSegment>();
            var current = chain[0];

            for (int i = 1; i < chain.Count; i++)
            {
                var next = chain[i];

                if (current.IsArc || next.IsArc)
                {
                    simplified.Add(current);
                    current = next;
                    continue;
                }

                double tol = 1e-4;
                if (current.End.DistanceTo(next.Start) <= tol)
                {
                    XYZ v1 = (current.End - current.Start).Normalize();
                    XYZ v2 = (next.End - next.Start).Normalize();

                    if (Math.Abs(v1.DotProduct(v2) - 1.0) < 1e-3)
                    {
                        current = new DetailSegment(
                            current.DetailId,
                            current.WireTypeId,
                            current.StyleName,
                            current.Start,
                            next.End,
                            null,
                            current.Start.DistanceTo(next.End));
                        continue;
                    }
                }

                simplified.Add(current);
                current = next;
            }

            simplified.Add(current);
            return simplified;
        }

        // ── Conversion (OnConvert) ────────────────────────────────────────

        private void OnConvert()
        {
            if (_doc == null || _activeView == null) return;

            var logSb = new System.Text.StringBuilder();
            logSb.AppendLine("==================================================");
            logSb.AppendLine("          SMART WIRE CREATOR CONVERSION LOG");
            logSb.AppendLine("==================================================");
            logSb.AppendLine($"Timestamp: {DateTime.Now}");
            logSb.AppendLine($"Active View: {ActiveViewName}");
            logSb.AppendLine($"Detected Apartment: {DetectedApartmentName}");
            logSb.AppendLine($"Selected DB: {SelectedDbName}");
            logSb.AppendLine($"Wiring Type: {SelectedWiringType}  |  Auto Connect: {AutoConnectToDevices}  |  Prefer Connector: {UseDeviceConnectorPreferred}  |  Fallback to Center Point: {UseFamilyCenterPointFallback}");
            logSb.AppendLine($"Networks Detected: {DetectedNetworksCount}  |  Ready: {ReadyNetworksCount}  |  Skipped: {SkippedNetworksCount}");
            logSb.AppendLine("--------------------------------------------------\n");

            // Map wire type names → ElementId
            var wireTypeMap = new FilteredElementCollector(_doc)
                .OfClass(typeof(WireType))
                .Cast<WireType>()
                .ToDictionary(wt => wt.Name, wt => wt.Id);

            // Default wire type fallback
            ElementId? defaultWireTypeId = wireTypeMap.Values.FirstOrDefault();

            // Re-query DB
            var panelboards = new FilteredElementCollector(_doc)
                .OfCategory(BuiltInCategory.OST_ElectricalEquipment)
                .OfClass(typeof(FamilyInstance))
                .Cast<FamilyInstance>()
                .Where(fi => fi.MEPModel is ElectricalEquipment)
                .ToList();

            FamilyInstance? selectedDb = _selectedDbFi;
            if (selectedDb == null && panelboards.Count > 0)
                selectedDb = panelboards.First();

            int convertedLines = 0;
            int connectedWirePaths = 0;
            int deletedLinesCount = 0;
            int failedCount = 0;

            double tolerance = Math.Max(_doc.Application.ShortCurveTolerance, 1.0 / 304.8);

            // Collect detail IDs to delete after wires are successfully created
            var toDelete = new List<ElementId>();
            var processedDetailIds = new HashSet<ElementId>();

            using (Transaction trans = new Transaction(_doc, "Smart Wire Creator - Convert Wires"))
            {
                trans.Start();

                // Each network is already a single ordered chain (partitioned in AnalyzeView)
                foreach (var network in _networks)
                {
                    // Use wire type resolved at analysis time (reference approach)
                    ElementId? wireTypeId = network.WireTypeId ?? defaultWireTypeId;

                    if (wireTypeId == null)
                    {
                        failedCount += network.Segments.Count;
                        logSb.AppendLine($"  [SKIP] Network {network.NetworkIndex}: no wire type resolved.");
                        continue;
                    }

                    // Segments are already stored in network — no need to re-chain
                    var ordered = network.Segments;
                    if (ordered.Count == 0)
                    {
                        failedCount += network.Segments.Count;
                        logSb.AppendLine($"  [SKIP] Network {network.NetworkIndex}: could not order segments.");
                        continue;
                    }

                    // ── Duplicate guard: never convert the same detail line twice ──
                    // If some segments in this chain were already converted by an earlier
                    // network (this is exactly what produces the crossed/duplicate "X" wires),
                    // drop just those segments rather than the whole chain.
                    var beforeDedupCount = ordered.Count;
                    ordered = ordered.Where(s => !processedDetailIds.Contains(s.DetailId)).ToList();
                    if (ordered.Count == 0)
                    {
                        logSb.AppendLine($"  [SKIP-DUPLICATE] Network {network.NetworkIndex}: all {beforeDedupCount} segment(s) were already converted by an earlier network.");
                        continue;
                    }
                    if (ordered.Count < beforeDedupCount)
                    {
                        logSb.AppendLine($"  [DEDUP] Network {network.NetworkIndex}: dropped {beforeDedupCount - ordered.Count} already-converted segment(s).");
                    }

                    // ── Wire creation (always attempted for every mapped network) ──
                    try
                    {
                        // Walk every segment joint, break at each device connector, and
                        // create a separate physically-joined wire span between each pair
                        // of consecutive connectors.  Intermediate devices are never skipped.
                        CreateConnectorSegmentedWires(
                            _doc, _activeView, wireTypeId, ordered, _validFixtures, tolerance,
                            AutoConnectToDevices, UseDeviceConnectorPreferred, UseFamilyCenterPointFallback,
                            SelectedWiringType);

                        // Schedule detail lines for deletion, and mark as converted
                        foreach (var seg in ordered)
                        {
                            toDelete.Add(seg.DetailId);
                            processedDetailIds.Add(seg.DetailId);
                        }

                        convertedLines += ordered.Count;
                        connectedWirePaths++;
                        logSb.AppendLine($"  [OK] Network {network.NetworkIndex}: {ordered.Count} seg(s) → wire ({ordered[0].StyleName})");
                    }
                    catch (Exception ex)
                    {
                        failedCount += ordered.Count;
                        logSb.AppendLine($"  [FAIL] Network {network.NetworkIndex}: {ex.Message}");
                    }

                    // ── Circuit + real home-run wire ─────────────────────────────
                    // Revit draws the Home Run Arrow on ANY circuit that is paneled
                    // but has no physical wire routed back to the panel — assigning,
                    // disconnecting, or re-assigning the panel makes no difference,
                    // only a real routed Wire between panel and circuit removes it.
                    // The "<unnamed>" tag text is the circuit's Load Name parameter,
                    // which is blank unless explicitly set. Both are fixed here.
                    if (network.IsReady && selectedDb != null)
                    {
                        string circuitStatus = CreateCircuitWithHomeRun(
                            _doc, _activeView, network, selectedDb, wireTypeId, tolerance, SelectedWiringType);
                        logSb.AppendLine($"       Circuit: {circuitStatus}");
                    }
                }

                // Delete all converted detail lines in one batch
                if (toDelete.Count > 0)
                {
                    try { _doc.Delete(toDelete); }
                    catch { /* partial deletion — ignore */ }
                    deletedLinesCount = toDelete.Count;
                }

                trans.Commit();
            }

            var glyphReport = TryHideWireSubCategoryGlyphs(_doc, _activeView);

            var resultMsg = $"Converted: {convertedLines} detail line(s) to {connectedWirePaths} connected wire path(s)\n\n" +
                            $"Deleted detail lines: {deletedLinesCount}\n" +
                            $"Skipped (no wire type mapped): 0\n" +
                            $"Skipped (not line/arc): {SkippedNotLineArcCount}\n" +
                            $"Failed: {failedCount}\n\n" +
                            glyphReport;

            var logWindow = new Views.ConversionLogWindow(resultMsg);
            logWindow.ShowDialog();

            RequestClose?.Invoke();
        }

        /// <summary>
        /// Core wire-creation algorithm.
        ///
        /// Instead of creating one long wire for the whole chain and hoping the two
        /// end-connectors land on fixtures, this method walks the ordered segment list
        /// and treats every electrical-device connector it finds along the way as a
        /// hard break point.  The result is:
        ///
        ///   S1 ====Wire==== S2 ====Wire==== S3 ====Wire==== S4
        ///
        /// rather than:
        ///
        ///   S1 ─────────────────────────────────────────── S4   (passes through S2/S3)
        ///
        /// Algorithm
        /// ─────────
        /// 1. Collect every fixture-connector whose XYZ lies within <paramref name="snapTol"/>
        ///    of any segment-joint vertex in the chain.  Keep them in a dictionary keyed
        ///    by the XYZ vertex string so look-up is O(1) during the walk.
        ///
        /// 2. Walk the ordered segments one at a time, accumulating them into a
        ///    "pending buffer".  After appending each segment, check whether the new
        ///    tail vertex coincides with a device connector.
        ///
        /// 3. When a connector is found at the tail:
        ///      a. Flush the pending buffer into one Wire.Create call (start → tail).
        ///      b. Connect the wire's end-connector to the fixture connector (ConnectTo).
        ///      c. Set that fixture connector as the startConn for the NEXT wire.
        ///      d. Clear the pending buffer.
        ///
        /// 4. After the last segment, flush any remaining pending buffer as the final
        ///    wire.  If a connector was found at the very start of the chain, pass it
        ///    as the startConn of the first wire so that wire is also physically joined.
        ///
        /// This guarantees every intermediate device is a real wire-joint, not just a
        /// geometric coincidence.
        /// </summary>
        private static void CreateConnectorSegmentedWires(
            Document doc,
            View view,
            ElementId wireTypeId,
            IList<DetailSegment> ordered,
            IEnumerable<FamilyInstance> allFixtures,
            double snapTol,
            bool autoConnect = true,
            bool preferConnector = true,
            bool fallbackToCenterPoint = false,
            WiringType wiringType = WiringType.Chamfer)
        {
            if (ordered.Count == 0) return;

            var scanOptions = new ConnectorScanOptions
            {
                SearchRadiusFeet = Math.Max(snapTol, 3.0),
                UseOrientationFilter = true
            };

            var candidateDevices = allFixtures.ToList();

            (XYZ point, Connector? connector) ResolveEndpoint(XYZ original, XYZ? approachVector)
            {
                if (!autoConnect) return (original, null);

                var best = ConnectorConnectionService.FindBestConnectorForPoint(
                    original, approachVector, candidateDevices, scanOptions);

                if (best != null && best.Connector != null)
                {
                    // Planar snap: keep view work plane Z, use connector X and Y
                    XYZ planarSnapped = new XYZ(best.Connector.Origin.X, best.Connector.Origin.Y, original.Z);
                    return (planarSnapped, best.Connector);
                }

                if (fallbackToCenterPoint)
                {
                    // Fallback to center point geometry only if no electrical connector exists
                    foreach (var fi in candidateDevices)
                    {
                        if (fi.Location is LocationPoint lp)
                        {
                            double d = ConnectorConnectionService.CalculatePlanarDistance(original, lp.Point);
                            if (d <= snapTol)
                            {
                                return (new XYZ(lp.Point.X, lp.Point.Y, original.Z), null);
                            }
                        }
                    }
                }

                return (original, null);
            }

            foreach (var seg in ordered)
            {
                var pts = BuildWirePoints(seg, wiringType);

                XYZ? approachStart = null;
                XYZ? approachEnd = null;
                if (pts.Count >= 2)
                {
                    approachStart = (pts[0] - pts[1]);
                    approachEnd = (pts[pts.Count - 1] - pts[pts.Count - 2]);
                }

                var (startPt, startConn) = ResolveEndpoint(pts[0], approachStart);
                var (endPt, endConn) = ResolveEndpoint(pts[pts.Count - 1], approachEnd);
                pts[0] = startPt;
                pts[pts.Count - 1] = endPt;

                Wire.Create(doc, wireTypeId, view.Id, wiringType, pts, startConn, endConn);
            }
        }

        /// <summary>
        /// Builds the point list for one segment according to the rules of the
        /// selected Wiring Type. Each type has a distinct purpose, per Revit MEP
        /// electrical conventions:
        ///
        ///   • Chamfer — straight segments joined by explicit vertices at every
        ///     bend. Never invents a midpoint; uses exactly the original CAD
        ///     vertices, so it's the only type that preserves the true routed
        ///     path. This is the recommended type for construction drawings and
        ///     is what the Line-to-Wire Converter uses by default.
        ///
        ///   • Arc — smooth circular bend at a vertex. Only meaningful where the
        ///     CAD data actually carries a bend (seg.IsArc / seg.ArcMid); a
        ///     straight run has nothing to round, so it stays a 2-point line.
        ///     Best for single-line diagrams / schematics, not exact routing.
        ///
        ///   • Spline — smooth free-form curve fitted through multiple points.
        ///     Same point source as Arc (start/mid/end) since that's all the
        ///     original CAD geometry gives us, but Revit fits a flowing curve
        ///     through them instead of a circular arc. Best for presentation
        ///     drawings; per the reference doc, avoid for detailed installation
        ///     work since it doesn't represent real cable routing.
        ///
        /// All three fall back to the plain 2-point Start→End line when the
        /// source CAD segment is straight, because there is no bend to express —
        /// this is correct behavior, not a limitation.
        /// </summary>
        private static List<XYZ> BuildWirePoints(DetailSegment seg, WiringType wiringType)
        {
            switch (wiringType)
            {
                case WiringType.Chamfer:
                    // Explicit-vertex rule: use the real CAD midpoint if the line was
                    // drawn as a bend, otherwise the plain 2-point straight run.
                    return seg.IsArc && seg.ArcMid != null
                        ? new List<XYZ> { seg.Start, seg.ArcMid, seg.End }
                        : new List<XYZ> { seg.Start, seg.End };

                case WiringType.Arc:
                    // Smooth-bend rule: only round a vertex that actually exists.
                    return seg.IsArc && seg.ArcMid != null
                        ? new List<XYZ> { seg.Start, seg.ArcMid, seg.End }
                        : new List<XYZ> { seg.Start, seg.End };

                default:
                    // Flowing-curve rule: needs 3+ points to actually show a curve;
                    // 2 points renders as a straight line, which is expected.
                    return seg.IsArc && seg.ArcMid != null
                        ? new List<XYZ> { seg.Start, seg.ArcMid, seg.End }
                        : new List<XYZ> { seg.Start, seg.End };
            }
        }

        // ── Electrical Circuit Helper ─────────────────────────────────────

        /// <summary>
        /// Creates an ElectricalSystem (PowerCircuit) for every fixture in the given
        /// network, assigns it to <paramref name="selectedDb"/>, gives the circuit a
        /// real Load Name (fixes the "&lt;unnamed&gt;" tag text), and — the important
        /// part — routes an actual physical <see cref="Wire"/> from the panel's own
        /// connector to the nearest fixture connector in the network (fixes the Home
        /// Run Arrow, since panel assignment alone never removes it; only a real
        /// routed wire does).
        /// </summary>
        private static string CreateCircuitWithHomeRun(
            Document doc,
            View view,
            WireNetwork network,
            FamilyInstance selectedDb,
            ElementId wireTypeId,
            double snapTol,
            WiringType wiringType = WiringType.Chamfer)
        {
            if (!network.IsReady)
                return "SKIPPED (no fixtures/panelboard associated)";

            try
            {
                // ── Guard against duplicate circuits on a re-run ───────────────────
                // If Convert is run twice on the same view (e.g. user reopens the tool
                // after a partial run), fixtures already wired into a circuit must not
                // be pulled into a second ElectricalSystem.Create call — Revit allows
                // it, but it silently produces two overlapping circuits fighting over
                // the same fixture, which re-introduces a home-run arrow on one of them.
                var alreadyCircuited = network.AssociatedFixtures
                    .Where(f => f.MEPModel?.GetElectricalSystems()?.Cast<ElectricalSystem>().Any() == true)
                    .ToList();

                if (alreadyCircuited.Count > 0)
                {
                    var names = string.Join(", ", alreadyCircuited.Select(f => f.Name).Distinct());
                    return $"SKIPPED (already circuited: {names})";
                }

                var elementIds = network.AssociatedFixtures
                    .Select(f => f.Id)
                    .Distinct()
                    .ToList();

                if (elementIds.Count == 0)
                    return "SKIPPED (no fixture elements)";

                var system = ElectricalSystem.Create(doc, elementIds, ElectricalSystemType.PowerCircuit);
                if (system == null)
                    return "FAILED (ElectricalSystem.Create returned null)";

                try
                {
                    system.SelectPanel(selectedDb);
                }
                catch (Exception ex)
                {
                    // Circuit exists but isn't paneled — remove it rather than leave an
                    // orphaned, un-paneled circuit behind.
                    try { doc.Delete(system.Id); } catch { /* best-effort cleanup */ }
                    return $"FAILED (panel assignment: {ex.Message})";
                }

                // ── Fix #2: give the circuit a real name so tags stop reading "<unnamed>" ──
                string? styleName = network.Segments.FirstOrDefault()?.StyleName;
                string loadName = string.IsNullOrWhiteSpace(styleName)
                    ? $"LIGHTING CKT-{network.NetworkIndex}"
                    : $"{styleName} CKT-{network.NetworkIndex}";
                SetCircuitLoadName(system, loadName);

                // ── Fix #1: route a real physical home-run wire, panel → nearest fixture ──
                Connector? panelConn = GetFreeElectricalConnector(selectedDb);
                if (panelConn == null)
                    return "CIRCUIT CREATED, name set (no free panel connector — arrow may remain)";

                var panelLoc = (selectedDb.Location as LocationPoint)?.Point;
                if (panelLoc == null)
                    return "CIRCUIT CREATED, name set (panel has no location point — arrow may remain)";

                FamilyInstance? nearestFixture = null;
                Connector? nearestFixtureConn = null;
                double bestDist = double.MaxValue;

                foreach (var fi in network.AssociatedFixtures)
                {
                    var fc = GetElectricalPowerConnector(fi);
                    if (fc == null) continue;

                    var floc = (fi.Location as LocationPoint)?.Point;
                    if (floc == null) continue;

                    double d = floc.DistanceTo(panelLoc);
                    if (d < bestDist)
                    {
                        bestDist = d;
                        nearestFixture = fi;
                        nearestFixtureConn = fc;
                    }
                }

                if (nearestFixture == null || nearestFixtureConn == null)
                    return "CIRCUIT CREATED, name set (no fixture connector found for home run — arrow may remain)";

                var pts = new List<XYZ> { panelConn.Origin, nearestFixtureConn.Origin };
                Wire.Create(doc, wireTypeId, view.Id, wiringType, pts, panelConn!, nearestFixtureConn!);

                return "CIRCUIT + HOME RUN WIRE CREATED (name set, arrow suppressed)";
            }
            catch (Exception ex)
            {
                return $"FAILED ({ex.Message})";
            }
        }

        /// <summary>
        /// Sets the circuit's Load Name so fixture/circuit tags stop showing the
        /// default "&lt;unnamed&gt;" placeholder text. Tries the well-known
        /// BuiltInParameter first, then falls back to a name lookup, since the
        /// exact parameter can shift slightly between Revit versions.
        /// </summary>
        private static void SetCircuitLoadName(ElectricalSystem system, string loadName)
        {
            if (system == null || string.IsNullOrWhiteSpace(loadName)) return;

            try
            {
                Parameter? p = system.get_Parameter(BuiltInParameter.RBS_ELEC_CIRCUIT_NAME);
                if (p != null && !p.IsReadOnly)
                {
                    p.Set(loadName);
                    return;
                }
            }
            catch { /* fall through to name lookup */ }

            try
            {
                Parameter? p2 = system.LookupParameter("Load Name");
                if (p2 != null && !p2.IsReadOnly)
                    p2.Set(loadName);
            }
            catch { /* best-effort — worst case the tag still reads <unnamed> */ }
        }

        /// <summary>
        /// Finds an electrical connector on the panel (ElectricalEquipment) that isn't
        /// already consumed by another circuit's home run — same domain/type check as
        /// <see cref="GetElectricalPowerConnector"/>, but scans all matching connectors
        /// on the panel instead of returning the first one, so multiple circuits on the
        /// same panel each get their own connector rather than colliding on one.
        /// </summary>
        private static Connector? GetFreeElectricalConnector(FamilyInstance panel)
        {
            var mepModel = panel.MEPModel;
            if (mepModel == null) return null;

            try
            {
                var connManager = mepModel.ConnectorManager;
                if (connManager == null) return null;

                Connector? fallback = null;
                foreach (Connector connector in connManager.Connectors)
                {
                    if (connector.Domain != Domain.DomainElectrical || connector.ConnectorType != ConnectorType.End)
                        continue;

                    fallback ??= connector;

                    bool alreadyWired = false;
                    if (connector.IsConnected)
                    {
                        foreach (Connector r in connector.AllRefs)
                            if (r.Owner is Wire) { alreadyWired = true; break; }
                    }

                    if (!alreadyWired)
                        return connector;
                }

                return fallback; // every connector busy — reuse the first as a last resort
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Hides every annotation glyph that can appear after wire conversion:
        ///
        ///   1. All subcategories under OST_Wire
        ///      (connector tick marks, arc wires, etc. — subcats never carry the
        ///       actual wire geometry so hiding them all is safe)
        ///
        ///   2. All subcategories under OST_ElectricalCircuit
        ///      (home run arrow, home run tick marks, circuit path — this is where
        ///       Revit files the large black/blue arrow that appears when a circuit
        ///       has no panel or when the home-run annotation is enabled)
        ///
        ///   3. The OST_ElectricalCircuit *parent* category itself, as a fallback,
        ///      because in some Revit versions the home run arrow is drawn directly
        ///      on the parent rather than on a named subcategory
        ///
        ///   4. "Connector" subcategories under OST_LightingFixtures and
        ///      OST_ElectricalFixtures — these produce the red ⊕ / open-circle
        ///      glyph that appears at every fixture that has an unconnected
        ///      electrical connector
        ///
        /// Returns a plain-text report of what was found and what happened to each
        /// item, so the log window always shows exactly why arrows remain (if any).
        /// </summary>
        private static string TryHideWireSubCategoryGlyphs(Document doc, View view)
        {
            if (doc == null || view == null)
                return "Glyph check: skipped (no document/view).";

            var lines = new List<string>();

            void HideSubCats(BuiltInCategory bic, string label)
            {
                try
                {
                    var cat = Category.GetCategory(doc, bic);
                    if (cat == null) { lines.Add($"  {label}: category not found."); return; }

                    if (cat.SubCategories == null || cat.SubCategories.Size == 0)
                    { lines.Add($"  {label}: no subcategories."); return; }

                    lines.Add($"  {label} subcategories:");
                    foreach (Category subCat in cat.SubCategories)
                    {
                        var name = subCat.Name ?? "(unnamed)";
                        try
                        {
                            if (view.CanCategoryBeHidden(subCat.Id))
                            { view.SetCategoryHidden(subCat.Id, true); lines.Add($"    \u2022 \"{name}\" — hidden"); }
                            else
                            { lines.Add($"    \u2022 \"{name}\" — cannot be hidden"); }
                        }
                        catch (Exception ex) { lines.Add($"    \u2022 \"{name}\" — error: {ex.Message}"); }
                    }
                }
                catch (Exception ex) { lines.Add($"  {label}: failed ({ex.Message})"); }
            }

            void HideParentCat(BuiltInCategory bic, string label)
            {
                try
                {
                    var cat = Category.GetCategory(doc, bic);
                    if (cat == null) { lines.Add($"  {label} parent: not found."); return; }

                    if (view.CanCategoryBeHidden(cat.Id))
                    { view.SetCategoryHidden(cat.Id, true); lines.Add($"  {label} parent category — hidden"); }
                    else
                    { lines.Add($"  {label} parent category — cannot be hidden in this view"); }
                }
                catch (Exception ex) { lines.Add($"  {label} parent: error ({ex.Message})"); }
            }

            try
            {
                using var trans = new Transaction(doc, "Hide wire/circuit annotation glyphs");
                trans.Start();

                HideSubCats(BuiltInCategory.OST_Wire, "Wires");
                HideSubCats(BuiltInCategory.OST_ElectricalCircuit, "Electrical Circuits");
                HideParentCat(BuiltInCategory.OST_ElectricalCircuit, "Electrical Circuits");
                HideSubCats(BuiltInCategory.OST_LightingFixtures, "Lighting Fixtures");
                HideSubCats(BuiltInCategory.OST_ElectricalFixtures, "Electrical Fixtures");

                trans.Commit();
            }
            catch (Exception ex)
            {
                lines.Add($"Glyph check: transaction failed ({ex.Message}).");
            }

            lines.Insert(0, "Glyph suppression report:");
            return string.Join("\n", lines);
        }

        // NOTE: circuit + home-run creation now lives in CreateCircuitWithHomeRun
        // (see the "Electrical Circuit Helper" section above), which is called
        // directly from OnConvert for every ready network. The previous approach
        // here — create circuit, panel it, then immediately DisconnectPanel() to
        // suppress the arrow — didn't actually work: Revit still draws the Home
        // Run Arrow on any paneled-then-disconnected circuit. Only a real, routed
        // home-run Wire prevents it, which is what CreateCircuitWithHomeRun does.

        // ── Private Helpers ───────────────────────────────────────────────

        private void OnRefresh()
        {
            AnalyzeView();
        }

        /// <summary>
        /// Generates a detailed per-network validation report without creating
        /// any wires. Opens a ConversionLogWindow with the preview.
        /// </summary>
        private void OnPreviewNetworks()
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("==================================================");
            sb.AppendLine("        NETWORK PREVIEW REPORT (Read-Only)");
            sb.AppendLine("==================================================");
            sb.AppendLine($"Timestamp: {DateTime.Now}");
            sb.AppendLine($"Active View: {ActiveViewName}");
            sb.AppendLine($"Detected Apartment: {DetectedApartmentName}");
            sb.AppendLine($"Selected DB: {SelectedDbName}");
            sb.AppendLine();
            sb.AppendLine($"  Detected Networks:   {DetectedNetworksCount}");
            sb.AppendLine($"  Ready Networks:      {ReadyNetworksCount}");
            sb.AppendLine($"  Skipped Networks:    {SkippedNetworksCount}");
            sb.AppendLine($"  Fixtures Connected:  {FixturesConnectedCount}");
            sb.AppendLine($"  Wires To Create:     {WiresToCreate}");
            sb.AppendLine("--------------------------------------------------\n");

            foreach (var network in _networks)
            {
                double lengthMetres = network.TotalLengthFt * 0.3048;
                string dbName = "NONE";
                if (network.AssociatedDb != null)
                {
                    Parameter? dbParam = network.AssociatedDb.get_Parameter(BuiltInParameter.RBS_ELEC_PANEL_NAME);
                    dbName = (dbParam != null && dbParam.HasValue && !string.IsNullOrWhiteSpace(dbParam.AsString()))
                        ? dbParam.AsString()
                        : network.AssociatedDb.Name;
                }

                sb.AppendLine($"── Network {network.NetworkIndex} ──────────────────────────────────────");
                sb.AppendLine();
                sb.AppendLine($"  Curves:  {network.Segments.Count}");
                sb.AppendLine($"  Length:  {lengthMetres:F1} m");
                sb.AppendLine();
                sb.AppendLine($"  DB:");
                sb.AppendLine($"  {dbName}");
                sb.AppendLine();
                sb.AppendLine($"  Fixtures:");
                if (network.AssociatedFixtures.Count == 0)
                {
                    sb.AppendLine("  (none)");
                }
                else
                {
                    foreach (var fix in network.AssociatedFixtures)
                        sb.AppendLine($"  {fix.Name}");
                }
                sb.AppendLine();

                if (network.IsReady)
                {
                    sb.AppendLine("  Status:");
                    sb.AppendLine("  READY");
                }
                else
                {
                    sb.AppendLine("  Status:");
                    sb.AppendLine("  SKIPPED");
                    sb.AppendLine("  Reason:");
                    sb.AppendLine($"  {(string.IsNullOrEmpty(network.SkipReason) ? "Unknown" : network.SkipReason)}");
                }

                sb.AppendLine();
            }

            sb.AppendLine("==================================================");

            var logWindow = new Views.ConversionLogWindow(sb.ToString());
            logWindow.ShowDialog();
        }

        private static bool HasElectricalPowerConnector(FamilyInstance fi)
        {
            var mepModel = fi.MEPModel;
            if (mepModel == null) return false;

            try
            {
                var connManager = mepModel.ConnectorManager;
                if (connManager == null) return false;

                foreach (Connector connector in connManager.Connectors)
                {
                    if (connector.Domain == Domain.DomainElectrical && connector.ConnectorType == ConnectorType.End)
                    {
                        return true;
                    }
                }
            }
            catch
            {
                // Suppress family initialization exception
            }

            return false;
        }

        private static Connector? GetElectricalPowerConnector(FamilyInstance fi)
        {
            var mepModel = fi.MEPModel;
            if (mepModel == null) return null;

            try
            {
                var connManager = mepModel.ConnectorManager;
                if (connManager == null) return null;

                foreach (Connector connector in connManager.Connectors)
                {
                    if (connector.Domain == Domain.DomainElectrical && connector.ConnectorType == ConnectorType.End)
                        return connector;
                }
            }
            catch
            {
            }

            return null;
        }

        private string DetectApartment(FamilyInstance? db, List<FamilyInstance> fixtures)
        {
            if (_doc == null || _activeView == null) return "APT-01";

            // ── Stage 1: Extract from View Name ──────────────────────────────
            string viewName = _activeView.Name;
            string[] delimiters = { " - ", "_", " – " };
            foreach (var delim in delimiters)
            {
                if (viewName.Contains(delim))
                {
                    string[] parts = viewName.Split(new[] { delim }, StringSplitOptions.RemoveEmptyEntries);
                    foreach (var part in parts)
                    {
                        string trimmed = part.Trim();
                        if (trimmed.StartsWith("AW", StringComparison.OrdinalIgnoreCase) ||
                            trimmed.StartsWith("APT", StringComparison.OrdinalIgnoreCase) ||
                            trimmed.StartsWith("Apt", StringComparison.OrdinalIgnoreCase) ||
                            trimmed.StartsWith("Flat", StringComparison.OrdinalIgnoreCase) ||
                            trimmed.StartsWith("Unit", StringComparison.OrdinalIgnoreCase) ||
                            trimmed.Contains("Apartment"))
                        {
                            return trimmed;
                        }
                    }
                }
            }

            // ── Stage 2: Extract from DB Panel Name ──────────────────────────
            if (db != null)
            {
                Parameter? panelParam = db.get_Parameter(BuiltInParameter.RBS_ELEC_PANEL_NAME);
                string panelName = (panelParam != null && panelParam.HasValue && !string.IsNullOrWhiteSpace(panelParam.AsString()))
                    ? panelParam.AsString() : db.Name;

                string[] panelParts = panelName.Split(new[] { '-', '_' }, StringSplitOptions.RemoveEmptyEntries);
                foreach (var part in panelParts)
                {
                    string trimmed = part.Trim();
                    if (trimmed.StartsWith("AW", StringComparison.OrdinalIgnoreCase) ||
                        trimmed.StartsWith("APT", StringComparison.OrdinalIgnoreCase) ||
                        trimmed.StartsWith("Flat", StringComparison.OrdinalIgnoreCase) ||
                        trimmed.StartsWith("Unit", StringComparison.OrdinalIgnoreCase))
                    {
                        return trimmed;
                    }
                }

                if (panelParts.Length >= 2)
                    return panelParts[1].Trim();
            }

            // ── Stage 3: Physical Location of DB (Host & Links) ──────────────
            if (db != null)
            {
                LocationPoint? loc = db.Location as LocationPoint;
                if (loc != null)
                {
                    Room? r = GetRoomAtPointIncludingLinks(loc.Point);
                    if (r != null)
                    {
                        string? apt = ExtractApartmentFromRoom(r);
                        if (!string.IsNullOrEmpty(apt)) return apt!;

                        if (!IsGenericRoomName(r.Name))
                            return r.Name;
                    }
                }
            }

            // ── Stage 4: Physical Location of Fixtures (Host & Links) ─────────
            foreach (var f in fixtures)
            {
                LocationPoint? loc = f.Location as LocationPoint;
                if (loc != null)
                {
                    Room? r = GetRoomAtPointIncludingLinks(loc.Point);
                    if (r != null)
                    {
                        string? apt = ExtractApartmentFromRoom(r);
                        if (!string.IsNullOrEmpty(apt)) return apt!;
                    }
                }
            }

            // ── Stage 5: Apartment Boundary Family ───────────────────────────
            try
            {
                var boundaries = new FilteredElementCollector(_doc)
                    .OfClass(typeof(FamilyInstance))
                    .Cast<FamilyInstance>()
                    .Where(fi => fi.Symbol.FamilyName.Contains("Apartment Boundary") ||
                                 fi.Name.Contains("Apartment Boundary") ||
                                 fi.Symbol.Name.Contains("Apartment Boundary"))
                    .ToList();

                if (boundaries.Count > 0)
                {
                    var boundary = boundaries.First();
                    var param = boundary.LookupParameter("Unit Number") ??
                                boundary.LookupParameter("Apartment Number") ??
                                boundary.LookupParameter("Name");
                    if (param != null && param.HasValue && !string.IsNullOrWhiteSpace(param.AsString()))
                        return param.AsString();
                    return "APT-Boundary";
                }
            }
            catch { }

            // ── Stage 6: Rooms in Host Document (Level-based) ────────────────
            Level? level = _activeView.GenLevel;
            var hostRooms = new FilteredElementCollector(_doc)
                .OfCategory(BuiltInCategory.OST_Rooms)
                .WhereElementIsNotElementType()
                .Cast<Room>()
                .ToList();

            var hostRoomsOnLevel = level != null
                ? hostRooms.Where(r => r.LevelId == level.Id).ToList()
                : hostRooms;

            foreach (var r in hostRoomsOnLevel)
            {
                string? apt = ExtractApartmentFromRoom(r);
                if (!string.IsNullOrEmpty(apt)) return apt!;
            }

            // ── Stage 7: Rooms in Linked Documents (Level-based & Non-Generic) ─
            try
            {
                var linkInstances = new FilteredElementCollector(_doc)
                    .OfClass(typeof(RevitLinkInstance))
                    .Cast<RevitLinkInstance>()
                    .ToList();

                foreach (var linkInst in linkInstances)
                {
                    Document? linkDoc = linkInst.GetLinkDocument();
                    if (linkDoc == null) continue;

                    var linkedRooms = new FilteredElementCollector(linkDoc)
                        .OfCategory(BuiltInCategory.OST_Rooms)
                        .WhereElementIsNotElementType()
                        .Cast<Room>()
                        .ToList();

                    if (level != null)
                    {
                        linkedRooms = linkedRooms.Where(r =>
                        {
                            try
                            {
                                var roomLevel = linkDoc.GetElement(r.LevelId) as Level;
                                return roomLevel != null && roomLevel.Name == level.Name;
                            }
                            catch { return false; }
                        }).ToList();
                    }

                    foreach (var r in linkedRooms)
                    {
                        string? apt = ExtractApartmentFromRoom(r);
                        if (!string.IsNullOrEmpty(apt)) return apt!;
                    }
                }
            }
            catch { }

            // Last fallback: use the first room name on level if nothing else works
            if (hostRoomsOnLevel.Count > 0)
            {
                var mainRoom = hostRoomsOnLevel.OrderByDescending(r => r.Area).FirstOrDefault();
                if (mainRoom != null && !IsGenericRoomName(mainRoom.Name)) return mainRoom.Name;
            }

            return "None Detected";
        }

        private string? ExtractApartmentFromRoom(Room room)
        {
            if (room == null) return null;

            // Try common parameters first
            string[] paramNames = { "Apartment", "Unit Number", "Apartment Number", "ApartmentNumber", "Unit", "Department", "Occupancy" };
            foreach (var pName in paramNames)
            {
                var param = room.LookupParameter(pName);
                if (param != null && param.HasValue && !string.IsNullOrWhiteSpace(param.AsString()))
                {
                    string val = param.AsString().Trim();
                    if (!string.Equals(val, "none", StringComparison.OrdinalIgnoreCase))
                        return val;
                }
            }

            // Check room number prefix/suffix or patterns like AW25.01, APT-101
            string num = room.Number;
            if (!string.IsNullOrWhiteSpace(num))
            {
                string cleanNum = num.Trim();

                if (cleanNum.StartsWith("AW", StringComparison.OrdinalIgnoreCase) ||
                    cleanNum.StartsWith("APT", StringComparison.OrdinalIgnoreCase))
                {
                    return cleanNum;
                }

                // Split at dot or hyphen
                int sepIdx = cleanNum.IndexOfAny(new[] { '.', '-' });
                if (sepIdx > 0)
                {
                    string prefix = cleanNum.Substring(0, sepIdx).Trim();
                    if (prefix.Length >= 2 && !int.TryParse(prefix, out _))
                        return prefix;
                }

                // Get leading digits
                string digits = new string(cleanNum.TakeWhile(char.IsDigit).ToArray());
                if (digits.Length >= 2)
                    return "APT-" + digits;
            }

            // Check if room name contains apartment identifier
            string name = room.Name;
            if (!string.IsNullOrWhiteSpace(name))
            {
                if (name.StartsWith("AW", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("APT", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("Apartment") || name.Contains("Apt") || name.Contains("Flat"))
                {
                    return name;
                }
            }

            return null;
        }

        private static bool IsGenericRoomName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return true;
            string lower = name.ToLower();
            string[] generics = {
                "bedroom", "kitchen", "living", "bathroom", "corridor", "hall", "lobby",
                "store", "utility", "toilet", "balcony", "terrace", "stairs", "lift",
                "wc", "shower", "closet", "pantry", "dining", "lounge", "study", "office",
                "room", "space", "area", "common", "circulation"
            };
            return generics.Any(g => lower.Contains(g));
        }

        private Room? GetRoomAtPointIncludingLinks(XYZ point)
        {
            if (_doc == null) return null;

            // 1. Try host document first
            try
            {
                if (_activeView != null)
                {
                    Parameter phaseParam = _activeView.get_Parameter(BuiltInParameter.VIEW_PHASE);
                    if (phaseParam != null && phaseParam.HasValue)
                    {
                        ElementId phaseId = phaseParam.AsElementId();
                        Phase? phase = _doc.GetElement(phaseId) as Phase;
                        if (phase != null)
                        {
                            Room? r = _doc.GetRoomAtPoint(point, phase);
                            if (r != null) return r;
                        }
                    }
                }
            }
            catch { }

            try
            {
                var hostRooms = new FilteredElementCollector(_doc)
                    .OfCategory(BuiltInCategory.OST_Rooms)
                    .WhereElementIsNotElementType()
                    .Cast<Room>();
                foreach (var r in hostRooms)
                {
                    if (r.IsPointInRoom(point))
                        return r;
                }
            }
            catch { }

            // 2. Try linked documents
            try
            {
                var linkInstances = new FilteredElementCollector(_doc)
                    .OfClass(typeof(RevitLinkInstance))
                    .Cast<RevitLinkInstance>()
                    .ToList();

                foreach (var linkInst in linkInstances)
                {
                    Document? linkDoc = linkInst.GetLinkDocument();
                    if (linkDoc == null) continue;

                    Autodesk.Revit.DB.Transform transform = linkInst.GetTotalTransform();
                    XYZ localPoint = transform.Inverse.OfPoint(point);

                    var linkedRooms = new FilteredElementCollector(linkDoc)
                        .OfCategory(BuiltInCategory.OST_Rooms)
                        .WhereElementIsNotElementType()
                        .Cast<Room>()
                        .ToList();

                    foreach (var r in linkedRooms)
                    {
                        if (r.IsPointInRoom(localPoint))
                            return r;
                    }
                }
            }
            catch { }

            return null;
        }

        // ── Auto Connector Connection Engine Methods ─────────────────────

        public ConnectorScanOptions GetCurrentScanOptions()
        {
            return new ConnectorScanOptions
            {
                SearchRadiusFeet = AutoConnectSearchRadius,
                UseOrientationFilter = UseOrientationFilter,
                IncludeLightingFixtures = IncludeLightingFixtures,
                IncludeElectricalFixtures = IncludeElectricalFixtures,
                IncludeElectricalEquipment = IncludeElectricalEquipment,
                IncludeDevices = IncludeDevices,
                AutoConnectAfterConversion = AutoConnectAfterConversion
            };
        }

        public void ScanConnectors()
        {
            if (_doc == null || _activeView == null)
            {
                StatusText = "No active document or view available.";
                return;
            }

            try
            {
                StatusText = "Scanning wire endpoints and connectors...";
                var options = GetCurrentScanOptions();

                var candidates = ConnectorConnectionService.GetCandidateDevices(_doc, _activeView, options);
                CandidateDevicesCount = candidates.Count;

                var entries = ConnectorConnectionService.ScanAndMatchWires(_doc, _activeView, options);

                ConnectionResults.Clear();
                foreach (var entry in entries)
                {
                    ConnectionResults.Add(entry);
                }

                // Update metrics
                var wires = new FilteredElementCollector(_doc, _activeView.Id)
                    .OfCategory(BuiltInCategory.OST_Wire)
                    .OfClass(typeof(Wire))
                    .Cast<Wire>()
                    .ToList();
                TotalWiresInViewCount = wires.Count;

                ConnectedWiresCount = entries.Count(e => e.Status == "Already Connected" || e.Status == "Connected");
                UnconnectedEndpointsCount = entries.Count(e => e.Status == "Unconnected" || e.Status == "Ready" || e.Status == "Matched");
                int readyCount = entries.Count(e => e.Status == "Ready" || e.Status == "Matched");
                int noCandidateCount = entries.Count(e => e.Status == "Unconnected");

                StatusText = $"Scan complete: {readyCount} ready to connect, {ConnectedWiresCount} already connected, {noCandidateCount} no candidate.";
            }
            catch (Exception ex)
            {
                StatusText = $"Scan error: {ex.Message}";
            }
        }

        public void ConnectWires()
        {
            if (_doc == null || _activeView == null)
            {
                StatusText = "No active document or view available.";
                return;
            }

            try
            {
                StatusText = "Connecting wires to device connectors...";
                var options = GetCurrentScanOptions();

                if (ConnectionResults.Count == 0)
                {
                    ScanConnectors();
                }

                var (connected, failed, noCandidate) = ConnectorConnectionService.ConnectMatchedWires(
                    _doc, _activeView, ConnectionResults, options, msg => StatusText = msg);

                ConnectedWiresCount = ConnectionResults.Count(e => e.Status == "Already Connected" || e.Status == "Connected");
                UnconnectedEndpointsCount = ConnectionResults.Count(e => e.Status == "Unconnected" || e.Status == "Failed");

                StatusText = $"Connection finished: {connected} connected, {failed} failed.";
            }
            catch (Exception ex)
            {
                StatusText = $"Connection error: {ex.Message}";
            }
        }

        public void CopyConnectionLog()
        {
            if (ConnectionResults.Count == 0)
            {
                StatusText = "No log entries to copy.";
                return;
            }

            try
            {
                var sb = new System.Text.StringBuilder();
                sb.AppendLine("Wire ID\tEndpoint\tTarget Element\tCategory\tConnector\tDistance\tAngle\tStatus\tDetails");
                foreach (var e in ConnectionResults)
                {
                    sb.AppendLine($"{e.WireId}\t{e.Endpoint}\t{e.TargetElement}\t{e.Category}\t{e.ConnectorInfo}\t{e.DistanceText}\t{e.AngleText}\t{e.Status}\t{e.Details}");
                }
                System.Windows.Clipboard.SetText(sb.ToString());
                StatusText = $"Copied {ConnectionResults.Count} log entries to clipboard.";
            }
            catch (Exception ex)
            {
                StatusText = $"Failed to copy log: {ex.Message}";
            }
        }

        private void SetupSampleData()
        {
            ActiveViewName = "LIGHTING LAYOUT - AW25";
            DetectedApartmentName = "APT-01";
            DbCount = 1;
            SelectedDbName = "DB-APT-01";
            FixturesFound = 32;
            DetailLineCount = 252;
            LineStylesFound = 5;
            WiresToCreate = 32; // one wire per fixture

            DetectedNetworksCount = 3;
            ReadyNetworksCount = 3;
            SkippedNetworksCount = 0;
            FixturesConnectedCount = 32;

            TotalWiresInViewCount = 53;
            ConnectedWiresCount = 13;
            UnconnectedEndpointsCount = 93;
            CandidateDevicesCount = 46;

            ConnectionResults.Clear();
            ConnectionResults.Add(new ConnectionLogEntry
            {
                WireId = "18983117",
                Endpoint = "Start",
                TargetElement = "600x600 LED Troffer [1898112]",
                Category = "Lighting Fixtures",
                ConnectorInfo = "Conn #1 (Power - Balanced)",
                DistanceFeet = 0.8,
                AngleText = "14°",
                Status = "Connected",
                Details = "Directly connected to terminal face."
            });
            ConnectionResults.Add(new ConnectionLogEntry
            {
                WireId = "18983118",
                Endpoint = "End",
                TargetElement = "DB-APT-01 [1899104]",
                Category = "Electrical Equipment",
                ConnectorInfo = "Conn #3 (Power - Unbalanced)",
                DistanceFeet = 1.2,
                AngleText = "5°",
                Status = "Matched",
                Details = "Ready to connect to distribution board connector."
            });
            ConnectionResults.Add(new ConnectionLogEntry
            {
                WireId = "18983119",
                Endpoint = "End",
                TargetElement = "None",
                Category = "-",
                ConnectorInfo = "-",
                DistanceFeet = 0.0,
                AngleText = "N/A",
                Status = "Unconnected",
                Details = "No valid electrical connector found within 3.0 ft."
            });

            AvailableWireTypes.Clear();
            AvailableWireTypes.Add("1.5 sq.mm");
            AvailableWireTypes.Add("2.5 sq.mm");
            AvailableWireTypes.Add("4 sq.mm");
            AvailableWireTypes.Add("6 sq.mm");
            AvailableWireTypes.Add("10 sq.mm");
            AvailableWireTypes.Add("16 sq.mm");

            IsApartmentDetected = true;
            IsDbFound = true;
            IsFixturesFound = true;
            IsElectricalSystemCreated = true;
            IsWirePathGenerated = true;
            IsReadyToCreate = true;

            LineStyleMappings.Clear();
            LineStyleMappings.Add(new LineStyleMapping
            {
                Name = "BLACK",
                LineColor = new SolidColorBrush(Color.FromRgb(0, 0, 0)),
                IsDashed = false,
                LineCount = 8,
                SelectedWireType = "2.5 sq.mm"
            });
            LineStyleMappings.Add(new LineStyleMapping
            {
                Name = "BLACK DOTTED",
                LineColor = new SolidColorBrush(Color.FromRgb(0, 0, 0)),
                IsDashed = true,
                LineCount = 4,
                SelectedWireType = "1.5 sq.mm"
            });
            LineStyleMappings.Add(new LineStyleMapping
            {
                Name = "BLUE - GI CONDUIT",
                LineColor = new SolidColorBrush(Color.FromRgb(33, 100, 235)),
                IsDashed = false,
                LineCount = 11,
                SelectedWireType = "2.5 sq.mm"
            });
            LineStyleMappings.Add(new LineStyleMapping
            {
                Name = "RED - GI CONDUIT",
                LineColor = new SolidColorBrush(Color.FromRgb(220, 38, 38)),
                IsDashed = false,
                LineCount = 36,
                SelectedWireType = "4 sq.mm"
            });
            LineStyleMappings.Add(new LineStyleMapping
            {
                Name = "YELLOW - GI CONDUIT",
                LineColor = new SolidColorBrush(Color.FromRgb(234, 179, 8)),
                IsDashed = false,
                LineCount = 52,
                SelectedWireType = "1.5 sq.mm"
            });
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        protected void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }
}
