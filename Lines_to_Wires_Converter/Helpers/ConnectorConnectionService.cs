using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Electrical;
using Lines_to_Wires_Converter.ViewModels;

namespace Lines_to_Wires_Converter.Helpers
{
    /// <summary>
    /// Configuration options for the connector scanning and connection engine.
    /// </summary>
    public class ConnectorScanOptions
    {
        public double SearchRadiusFeet { get; set; } = 3.0; // default 3 ft (~900 mm)
        public bool UseOrientationFilter { get; set; } = true;
        public bool IncludeLightingFixtures { get; set; } = true;
        public bool IncludeElectricalFixtures { get; set; } = true;
        public bool IncludeElectricalEquipment { get; set; } = true; // DBs, panels, transformers
        public bool IncludeDevices { get; set; } = true; // Switches, sensors, comm, data, fire alarm, security
        public bool AutoConnectAfterConversion { get; set; } = true;
        public double MaxVerticalDeltaFeet { get; set; } = 15.0; // Storey/ceiling height filter
    }

    /// <summary>
    /// Candidate scoring for an individual connector.
    /// </summary>
    public class ConnectorCandidate
    {
        public FamilyInstance Device { get; set; } = null!;
        public Connector Connector { get; set; } = null!;
        public double DistanceFeet { get; set; }
        public double AngleDegrees { get; set; }
        public double Score { get; set; }
        public string SystemType { get; set; } = "Electrical";
        public string ConnectorDescription { get; set; } = string.Empty;
    }

    /// <summary>
    /// Dedicated service for scanning, scoring, matching, and connecting Revit wires
    /// to native MEP connectors on fixtures, panelboards, and electrical equipment across all orientations.
    /// Handles planar (2D) plan view projection so ceiling- and wall-mounted devices match accurately.
    /// </summary>
    public static class ConnectorConnectionService
    {
        /// <summary>
        /// Collects all candidate FamilyInstance elements in the view or document based on category filters.
        /// </summary>
        public static List<FamilyInstance> GetCandidateDevices(Document doc, View? view, ConnectorScanOptions options)
        {
            var categories = new List<BuiltInCategory>();

            if (options.IncludeLightingFixtures)
                categories.Add(BuiltInCategory.OST_LightingFixtures);

            if (options.IncludeElectricalFixtures)
                categories.Add(BuiltInCategory.OST_ElectricalFixtures);

            if (options.IncludeElectricalEquipment)
                categories.Add(BuiltInCategory.OST_ElectricalEquipment);

            if (options.IncludeDevices)
            {
                categories.Add(BuiltInCategory.OST_LightingDevices);
                categories.Add(BuiltInCategory.OST_CommunicationDevices);
                categories.Add(BuiltInCategory.OST_DataDevices);
                categories.Add(BuiltInCategory.OST_FireAlarmDevices);
                categories.Add(BuiltInCategory.OST_SecurityDevices);
            }

            if (categories.Count == 0)
                return new List<FamilyInstance>();

            var multiCategoryFilter = new ElementMulticategoryFilter(categories);

            FilteredElementCollector collector = view != null
                ? new FilteredElementCollector(doc, view.Id)
                : new FilteredElementCollector(doc);

            return collector
                .WherePasses(multiCategoryFilter)
                .OfClass(typeof(FamilyInstance))
                .Cast<FamilyInstance>()
                .Where(fi => fi.MEPModel?.ConnectorManager?.Connectors != null)
                .ToList();
        }

        /// <summary>
        /// Retrieves all valid electrical MEP connectors on a family instance.
        /// World coordinates (connector.Origin) are used so rotation and mirroring are naturally respected.
        /// </summary>
        public static List<Connector> GetAllElectricalConnectors(FamilyInstance fi)
        {
            var result = new List<Connector>();
            var mepModel = fi.MEPModel;
            if (mepModel == null) return result;

            try
            {
                var connManager = mepModel.ConnectorManager;
                if (connManager == null) return result;

                foreach (Connector conn in connManager.Connectors)
                {
                    if (conn == null) continue;

                    // Strictly electrical domain
                    if (conn.Domain == Domain.DomainElectrical)
                    {
                        result.Add(conn);
                    }
                }
            }
            catch
            {
                // Suppress any corrupt family connector exceptions safely
            }

            return result;
        }

        /// <summary>
        /// Calculates the planar (2D) distance between a wire endpoint and a connector origin.
        /// In Revit floor plan views, wires are drawn on the view work plane (Z = floor level),
        /// while fixtures and panels are hosted at ceiling or wall elevation (Z = 4 to 10 ft).
        /// Planar distance ensures connectors on ceiling/wall devices are accurately evaluated.
        /// </summary>
        public static double CalculatePlanarDistance(XYZ wirePoint, XYZ connOrigin)
        {
            double dx = wirePoint.X - connOrigin.X;
            double dy = wirePoint.Y - connOrigin.Y;
            return Math.Sqrt(dx * dx + dy * dy);
        }

        /// <summary>
        /// Finds the best matching connector for a specific wire endpoint coordinate and approach vector.
        /// Evaluates all connectors on all sides of candidate devices using planar distance + face orientation.
        /// Works across all family rotations, mirror states, and mounting heights.
        /// </summary>
        public static ConnectorCandidate? FindBestConnectorForPoint(
            XYZ wirePoint,
            XYZ? wireApproachVector,
            IEnumerable<FamilyInstance> candidateDevices,
            ConnectorScanOptions options)
        {
            ConnectorCandidate? bestCandidate = null;
            double lowestScore = double.MaxValue;
            double maxRadius = Math.Max(0.1, options.SearchRadiusFeet);

            foreach (var fi in candidateDevices)
            {
                var connectors = GetAllElectricalConnectors(fi);
                if (connectors.Count == 0) continue;

                int connIndex = 0;
                foreach (var conn in connectors)
                {
                    connIndex++;
                    XYZ connOrigin = conn.Origin;

                    // 1. Planar (2D) distance check in plan view
                    double dist2D = CalculatePlanarDistance(wirePoint, connOrigin);
                    if (dist2D > maxRadius) continue;

                    // 2. Vertical sanity check (ensure device is on the same storey/room, not multi-floors away)
                    double deltaZ = Math.Abs(wirePoint.Z - connOrigin.Z);
                    if (deltaZ > options.MaxVerticalDeltaFeet) continue;

                    // 3. Orientation / facing evaluation
                    double angleDeg = 0.0;
                    double orientationMultiplier = 1.0;

                    if (options.UseOrientationFilter)
                    {
                        try
                        {
                            Transform cs = conn.CoordinateSystem;
                            XYZ connNormal = cs.BasisZ;

                            // Project connector normal to XY plan
                            XYZ norm2D = new XYZ(connNormal.X, connNormal.Y, 0.0);
                            XYZ toWire2D = new XYZ(wirePoint.X - connOrigin.X, wirePoint.Y - connOrigin.Y, 0.0);

                            double normLen = norm2D.GetLength();
                            double toWireLen = toWire2D.GetLength();

                            if (normLen > 0.1 && toWireLen > 0.01)
                            {
                                XYZ normDir = norm2D.Normalize();
                                XYZ toWireDir = toWire2D.Normalize();

                                double facingDot = normDir.DotProduct(toWireDir);

                                // If connector face points towards the incoming wire, award alignment bonus
                                if (facingDot > 0.25)
                                {
                                    orientationMultiplier *= 0.80; // Facing the wire approach
                                }
                                // If connector face points away (e.g. opposite side of panelboard/box), penalize
                                else if (facingDot < -0.30)
                                {
                                    orientationMultiplier += 1.50;
                                }

                                double clampedDot = Math.Max(-1.0, Math.Min(1.0, facingDot));
                                angleDeg = Math.Acos(clampedDot) * (180.0 / Math.PI);
                            }
                            else if (wireApproachVector != null && wireApproachVector.GetLength() > 0.001)
                            {
                                // Connector faces vertically (e.g. top of fixture): check wire approach tangent
                                XYZ app2D = new XYZ(wireApproachVector.X, wireApproachVector.Y, 0.0);
                                if (app2D.GetLength() > 0.001 && toWireLen > 0.01)
                                {
                                    double dotApp = app2D.Normalize().DotProduct(toWire2D.Normalize());
                                    double clampedDot = Math.Max(-1.0, Math.Min(1.0, dotApp));
                                    angleDeg = Math.Acos(clampedDot) * (180.0 / Math.PI);
                                }
                            }
                        }
                        catch
                        {
                            // If coordinate system is unavailable, default orientationMultiplier = 1.0
                        }
                    }

                    // 4. Availability / multi-wire penalty
                    double busyMultiplier = 1.0;
                    try
                    {
                        if (conn.IsConnected)
                        {
                            bool hasWire = false;
                            foreach (Connector refConn in conn.AllRefs)
                            {
                                if (refConn.Owner is Wire)
                                {
                                    hasWire = true;
                                    break;
                                }
                            }
                            if (hasWire) busyMultiplier = 1.20;
                        }
                    }
                    catch { }

                    // Composite score: lower is better
                    double score = dist2D * orientationMultiplier * busyMultiplier;

                    if (score < lowestScore)
                    {
                        lowestScore = score;
                        string sysType = "Electrical Power";
                        try
                        {
                            sysType = conn.ElectricalSystemType.ToString();
                        }
                        catch { }

                        bestCandidate = new ConnectorCandidate
                        {
                            Device = fi,
                            Connector = conn,
                            DistanceFeet = dist2D,
                            AngleDegrees = angleDeg,
                            Score = score,
                            SystemType = sysType,
                            ConnectorDescription = $"Conn #{connIndex} ({sysType})"
                        };
                    }
                }
            }

            return bestCandidate;
        }

        /// <summary>
        /// STAGE 1: Scans all native Revit Wires in the active view, detects unconnected endpoints,
        /// and scores candidate device connectors without modifying the model.
        /// Populates ConnectionLogEntry results for user inspection.
        /// </summary>
        public static List<ConnectionLogEntry> ScanAndMatchWires(
            Document doc,
            View view,
            ConnectorScanOptions options)
        {
            var results = new List<ConnectionLogEntry>();

            var wires = new FilteredElementCollector(doc, view.Id)
                .OfCategory(BuiltInCategory.OST_Wire)
                .OfClass(typeof(Wire))
                .Cast<Wire>()
                .ToList();

            if (wires.Count == 0)
                return results;

            var candidateDevices = GetCandidateDevices(doc, view, options);

            foreach (var wire in wires)
            {
                var connManager = wire.ConnectorManager;
                if (connManager == null) continue;

                var wireConnectors = connManager.Connectors.Cast<Connector>().ToList();
                if (wireConnectors.Count < 2) continue;

                Connector startWireConn = wireConnectors[0];
                Connector endWireConn = wireConnectors[1];

                ProcessEndpointScan(wire, "Start", startWireConn, candidateDevices, options, results);
                ProcessEndpointScan(wire, "End", endWireConn, candidateDevices, options, results);
            }

            return results;
        }

        private static void ProcessEndpointScan(
            Wire wire,
            string endpointName,
            Connector wireConn,
            List<FamilyInstance> candidateDevices,
            ConnectorScanOptions options,
            List<ConnectionLogEntry> results)
        {
            XYZ pt = wireConn.Origin;

            // Check if already physically connected to a FamilyInstance
            bool isAlreadyConnectedToDevice = false;
            FamilyInstance? connectedFi = null;
            try
            {
                if (wireConn.IsConnected)
                {
                    foreach (Connector refConn in wireConn.AllRefs)
                    {
                        if (refConn.Owner is FamilyInstance fiOwner && fiOwner.Id != wire.Id)
                        {
                            isAlreadyConnectedToDevice = true;
                            connectedFi = fiOwner;
                            break;
                        }
                    }
                }
            }
            catch { }

            if (isAlreadyConnectedToDevice && connectedFi != null)
            {
                results.Add(new ConnectionLogEntry
                {
                    WireId = wire.Id.ToString(),
                    WireElementId = wire.Id,
                    Endpoint = endpointName,
                    WirePoint = pt,
                    TargetElement = $"{connectedFi.Name} [{connectedFi.Id}]",
                    TargetElementId = connectedFi.Id,
                    Category = connectedFi.Category?.Name ?? "Electrical",
                    ConnectorInfo = "Connected",
                    DistanceFeet = 0.0,
                    AngleText = "0°",
                    Status = "Already Connected",
                    Details = "Wire endpoint is already physically connected to an electrical device connector."
                });
                return;
            }

            // Calculate wire approach vector from wire geometry
            XYZ? approachVector = null;
            try
            {
                int vertexCount = wire.NumberOfVertices;
                if (vertexCount >= 2)
                {
                    if (endpointName == "Start")
                        approachVector = wire.GetVertex(0) - wire.GetVertex(1);
                    else
                        approachVector = wire.GetVertex(vertexCount - 1) - wire.GetVertex(vertexCount - 2);
                }
            }
            catch { }

            // Find best candidate connector
            var bestCandidate = FindBestConnectorForPoint(pt, approachVector, candidateDevices, options);

            if (bestCandidate != null)
            {
                var dev = bestCandidate.Device;
                results.Add(new ConnectionLogEntry
                {
                    WireId = wire.Id.ToString(),
                    WireElementId = wire.Id,
                    Endpoint = endpointName,
                    WirePoint = pt,
                    TargetElement = $"{dev.Name} [{dev.Id}]",
                    TargetElementId = dev.Id,
                    Category = dev.Category?.Name ?? "Electrical",
                    ConnectorInfo = bestCandidate.ConnectorDescription,
                    MatchedConnector = bestCandidate.Connector,
                    DistanceFeet = bestCandidate.DistanceFeet,
                    AngleText = bestCandidate.AngleDegrees > 0 ? $"{bestCandidate.AngleDegrees:F0}°" : "Aligned",
                    Score = bestCandidate.Score,
                    Status = "Matched",
                    Details = $"Candidate found within {bestCandidate.DistanceFeet:F2} ft. Ready to connect."
                });
            }
            else
            {
                results.Add(new ConnectionLogEntry
                {
                    WireId = wire.Id.ToString(),
                    WireElementId = wire.Id,
                    Endpoint = endpointName,
                    WirePoint = pt,
                    TargetElement = "None",
                    Category = "-",
                    ConnectorInfo = "-",
                    DistanceFeet = 0.0,
                    AngleText = "N/A",
                    Status = "Unconnected",
                    Details = $"No valid electrical connector found within {options.SearchRadiusFeet:F1} ft."
                });
            }
        }

        /// <summary>
        /// STAGE 2: Physically connects matched wires to candidate device connectors inside a Revit transaction.
        /// Never connects wire-to-wire or creates artificial connectors.
        /// If a connector fails, the wire remains unchanged and is reported in the log.
        /// </summary>
        public static (int connectedCount, int failedCount, int noCandidateCount) ConnectMatchedWires(
            Document doc,
            View view,
            IList<ConnectionLogEntry> entries,
            ConnectorScanOptions options,
            Action<string>? logger = null)
        {
            int connectedCount = 0;
            int failedCount = 0;

            var toConnect = entries.Where(e => (e.Status == "Matched" || e.Status == "Ready") && e.MatchedConnector != null && e.WireElementId != null).ToList();
            int noCandidateCount = entries.Count(e => e.Status == "Unconnected" || e.Status == "No Candidate");

            if (toConnect.Count == 0)
            {
                logger?.Invoke("No matched wire endpoints ready for connection.");
                return (0, 0, noCandidateCount);
            }

            using (var trans = new Transaction(doc, "Smart Wire Creator - Connect Wires to Devices"))
            {
                trans.Start();

                foreach (var entry in toConnect)
                {
                    try
                    {
                        var wire = doc.GetElement(entry.WireElementId!) as Wire;
                        if (wire == null)
                        {
                            entry.Status = "Failed";
                            entry.Details = "Wire element not found in document.";
                            failedCount++;
                            continue;
                        }

                        var targetConn = entry.MatchedConnector;
                        if (targetConn == null || !targetConn.IsValidObject)
                        {
                            entry.Status = "Failed";
                            entry.Details = "Target connector is invalid or disposed.";
                            failedCount++;
                            continue;
                        }

                        var cm = wire.ConnectorManager;
                        if (cm == null)
                        {
                            entry.Status = "Failed";
                            entry.Details = "Wire ConnectorManager is null.";
                            failedCount++;
                            continue;
                        }

                        // Locate wire endpoint connector closest in 2D to the target connector
                        Connector? bestWireConn = null;
                        double minPlanarDist = double.MaxValue;
                        foreach (Connector wc in cm.Connectors)
                        {
                            double d = CalculatePlanarDistance(wc.Origin, targetConn.Origin);
                            if (d < minPlanarDist)
                            {
                                minPlanarDist = d;
                                bestWireConn = wc;
                            }
                        }

                        if (bestWireConn == null)
                        {
                            entry.Status = "Failed";
                            entry.Details = "Could not locate matching wire endpoint connector.";
                            failedCount++;
                            continue;
                        }

                        // Connect directly
                        try
                        {
                            bestWireConn.ConnectTo(targetConn);
                            entry.Status = "Connected";
                            entry.Details = $"Successfully connected to {entry.TargetElement} {entry.ConnectorInfo}.";
                            connectedCount++;
                            logger?.Invoke($"[CONNECTED] Wire {entry.WireId} ({entry.Endpoint}) → {entry.TargetElement}");
                        }
                        catch (Exception exConn)
                        {
                            // Fallback: recreate wire with planar endpoint snapped to connector's (X, Y)
                            bool fallbackSucceeded = TryRecreateWireWithPlanarSnappedEndpoint(
                                doc, view, wire, entry.Endpoint, targetConn, out var newWire);

                            if (fallbackSucceeded && newWire != null)
                            {
                                entry.WireElementId = newWire.Id;
                                entry.WireId = newWire.Id.ToString();
                                entry.Status = "Connected";
                                entry.Details = $"Connected via planar endpoint snap to {entry.TargetElement} {entry.ConnectorInfo}.";
                                connectedCount++;
                                logger?.Invoke($"[CONNECTED-SNAP] Wire {entry.WireId} ({entry.Endpoint}) → {entry.TargetElement}");
                            }
                            else
                            {
                                entry.Status = "Failed";
                                entry.Details = $"Connection failed: {exConn.Message}";
                                failedCount++;
                                logger?.Invoke($"[FAILED] Wire {entry.WireId} ({entry.Endpoint}): {exConn.Message}");
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        entry.Status = "Failed";
                        entry.Details = $"Unexpected error: {ex.Message}";
                        failedCount++;
                        logger?.Invoke($"[ERROR] Wire {entry.WireId}: {ex.Message}");
                    }
                }

                trans.Commit();
            }

            return (connectedCount, failedCount, noCandidateCount);
        }

        /// <summary>
        /// Fallback method to recreate a wire when ConnectTo requires endpoint coincidence.
        /// Uses the connector's (X, Y) in world space while keeping the wire's view work plane elevation (Z),
        /// preserving exact planar geometry without 3D distortion.
        /// </summary>
        private static bool TryRecreateWireWithPlanarSnappedEndpoint(
            Document doc,
            View view,
            Wire oldWire,
            string endpoint,
            Connector targetConn,
            out Wire? newWire)
        {
            newWire = null;
            try
            {
                var wireTypeId = oldWire.GetTypeId();
                var wiringType = oldWire.WiringType;

                var pts = new List<XYZ>();
                int vertexCount = oldWire.NumberOfVertices;
                for (int i = 0; i < vertexCount; i++)
                {
                    pts.Add(oldWire.GetVertex(i));
                }

                if (pts.Count < 2) return false;

                Connector? startConn = null;
                Connector? endConn = null;

                var cm = oldWire.ConnectorManager;
                if (cm != null)
                {
                    var conns = cm.Connectors.Cast<Connector>().ToList();
                    if (conns.Count >= 2)
                    {
                        if (endpoint == "Start")
                        {
                            // Snap start point X, Y to target connector X, Y; maintain planar Z
                            pts[0] = new XYZ(targetConn.Origin.X, targetConn.Origin.Y, pts[0].Z);
                            startConn = targetConn;
                            foreach (Connector r in conns[1].AllRefs)
                                if (r.Owner is FamilyInstance) { endConn = r; break; }
                        }
                        else
                        {
                            // Snap end point X, Y to target connector X, Y; maintain planar Z
                            pts[pts.Count - 1] = new XYZ(targetConn.Origin.X, targetConn.Origin.Y, pts[pts.Count - 1].Z);
                            endConn = targetConn;
                            foreach (Connector r in conns[0].AllRefs)
                                if (r.Owner is FamilyInstance) { startConn = r; break; }
                        }
                    }
                }

                doc.Delete(oldWire.Id);
                newWire = Wire.Create(doc, wireTypeId, view.Id, wiringType, pts, startConn, endConn);
                return newWire != null;
            }
            catch
            {
                return false;
            }
        }
    }
}
