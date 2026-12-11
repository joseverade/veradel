using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SolidWorks.Interop.swpublished;
using VeradeAddin.Infrastructure;
using VeradeAddin.Logging;

namespace VeradeAddin.Services
{
    /// <summary>
    /// "Identificar rosca / taladro": a TOGGLE pick-mode. When the user activates the ribbon button it
    /// stays pressed and the add-in listens to the active assembly's selection events; every time the
    /// user clicks a hole's cylindrical face a Measure-style <see cref="ICallout"/> is shown in the
    /// graphics area: the thread (designation with pitch + thread length) on a threaded stretch, the
    /// diameter on anything else. A circular EDGE shows only its own Ø; a cone shows nothing. The box
    /// opens where the user last dragged one. Clicking the button again (or closing the document)
    /// leaves the mode.
    ///
    /// Recognition per click (best-effort, never throws into SolidWorks):
    ///   1) the face's owning feature IS a Hole Wizard  -> full data (thread + both diameters),
    ///   2) the face's owning feature IS a cosmetic thread,
    ///   3) fall back to measuring the cylinder, and match a sibling cosmetic thread by nominal
    ///      diameter to recover the thread callout for manually-threaded plain cuts — or, on the
    ///      OUTSIDE of a shaft, for a cosmetic thread applied to the boss (see IsExternalFace).
    /// COM stays isolated here.
    /// </summary>
    public sealed partial class SolidWorksService
    {
        // --- pick-mode session state ----------------------------------------------------------------
        private bool _pickActive;
        private IModelDoc2 _pickModel;
        private DAssemblyDocEvents_Event _pickEvents;
        private DAssemblyDocEvents_NewSelectionNotifyEventHandler _pickSelHandler;
        private DAssemblyDocEvents_DestroyNotifyEventHandler _pickDestroyHandler;
        // A selection can go away WITHOUT a NewSelectionNotify — clicking empty space, or SolidWorks
        // clearing it after adding a mate — so these two make sure the callout goes with it.
        private DAssemblyDocEvents_ClearSelectionsNotifyEventHandler _pickClearHandler;
        private DAssemblyDocEvents_AddMatePostNotify2EventHandler _pickMateHandler;
        private bool _calloutCheckPending;
        private ICallout _currentCallout;
        // Strong ref: SolidWorks holds the handler through a CCW, but keeping it here guarantees the
        // managed object outlives the callout so a drag callback can never hit a collected handler.
        private HoleCalloutHandler _currentCalloutHandler;
        // The entity the current callout is attached to, so we can tell an actual selection change
        // apart from the spurious NewSelectionNotify events fired while dragging the callout.
        private IEntity _calloutEntity;
        // What the current callout shows ("Label|Value" rows), so its text can be brought up to date
        // in place — and left alone when nothing changed.
        private List<string> _calloutLines;
        // Model-space position of the last callout's box, saved when it was hidden: the next callout
        // opens there. Kept for the whole SolidWorks session.
        private double[] _savedCalloutPos;
        private bool _calloutPosLogged;
        // Where the live callout's box was put (model space), and where it is now as far as the add-in
        // knows: SolidWorks reads ICallout.Position back as null, so a drag is followed with the mouse
        // (see OnPickMouseUp) and moves _calloutAnchor along.
        private double[] _calloutSetAt;
        private double[] _calloutAnchor;
        // Bumped on every new callout, so a drag is only credited to the callout it started on.
        private int _calloutSerial;
        private Mouse _pickMouse;
        private DMouseEvents_Event _pickMouseEvents;
        private DMouseEvents_MouseLBtnDownNotifyEventHandler _mouseDownHandler;
        private DMouseEvents_MouseLBtnUpNotifyEventHandler _mouseUpHandler;
        private double[] _mouseDownPx;
        private int _mouseDownSerial;
        private bool _dragLogged;
        // After a rebuild (editing a thread's length, say) the callout is re-read, deferred.
        private DAssemblyDocEvents_RegenPostNotifyEventHandler _pickRegenHandler;
        private bool _calloutRefreshPending;
        // Auto-resolve of lightweight components: one attempt per component per session, and never
        // two in flight (resolving fires selection events of its own).
        private readonly HashSet<string> _resolveAttempted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private bool _resolvePending;
        // Advanced-hole element stacks that could only be read through AccessSelections (which rolls the
        // model back), keyed by part path + feature name: read at most once per pick-mode session.
        private readonly Dictionary<string, List<AdvElement>> _advElementCache =
            new Dictionary<string, List<AdvElement>>(StringComparer.OrdinalIgnoreCase);
        private bool _advReadPending;
        // Holes already reported to the log, so the diagnostic is written once per hole, not per click.
        private readonly HashSet<string> _advLogged = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Same, for the cosmetic threads found under a cut feature.
        private readonly HashSet<string> _threadLogged = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Same, for the seed operation recovered from a matriz (pattern / mirror) feature.
        private readonly HashSet<string> _seedLogged = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public bool IsHolePickModeActive()
        {
            return _pickActive;
        }

        /// <summary>Flips pick-mode on/off. Returns the NEW active state (true = now listening).</summary>
        public bool ToggleHolePickMode()
        {
            if (_pickActive)
            {
                DeactivatePick();
                _log.Log("IdentificarRosca", "Assembly", LogOutcome.Success, "Pick-mode OFF");
                return false;
            }

            bool on = ActivatePick();
            _log.Log("IdentificarRosca", "Assembly",
                on ? LogOutcome.Success : LogOutcome.Cancel,
                on ? "Pick-mode ON" : "Pick-mode not started (no active assembly)");
            return on;
        }

        private bool ActivatePick()
        {
            var model = _sw.IActiveDoc2 as IModelDoc2;
            if (model == null || model.GetType() != (int)swDocumentTypes_e.swDocASSEMBLY)
            {
                ComRelease.Release(model);
                return false;
            }

            // Same wrapper seen through another interface, so this is ONE reference: it is held for the
            // whole pick session and given back by DeactivatePick.
            var ev = model as DAssemblyDocEvents_Event;
            if (ev == null)
            {
                ComRelease.Release(model);
                return false;
            }

            _pickModel = model;
            _pickEvents = ev;
            _pickSelHandler = OnPickNewSelection;
            _pickDestroyHandler = OnPickDestroy;

            try
            {
                ev.NewSelectionNotify += _pickSelHandler;
                ev.DestroyNotify += _pickDestroyHandler;
            }
            catch
            {
                DeactivatePick();
                return false;
            }

            // Best-effort: without them the callout can outlive its selection, but the mode still works.
            _pickClearHandler = OnPickClearSelections;
            _pickMateHandler = OnPickMateAdded;
            _pickRegenHandler = OnPickRegenPost;
            try { ev.ClearSelectionsNotify += _pickClearHandler; } catch { _pickClearHandler = null; }
            try { ev.AddMatePostNotify2 += _pickMateHandler; } catch { _pickMateHandler = null; }
            try { ev.RegenPostNotify += _pickRegenHandler; } catch { _pickRegenHandler = null; }

            HookPickMouse(model);
            _pickActive = true;

            // If something hole-like is already selected, show it right away.
            try { RefreshCalloutFromSelection(); } catch { }
            return true;
        }

        private void DeactivatePick()
        {
            try { if (_pickEvents != null && _pickSelHandler != null) _pickEvents.NewSelectionNotify -= _pickSelHandler; } catch { }
            try { if (_pickEvents != null && _pickDestroyHandler != null) _pickEvents.DestroyNotify -= _pickDestroyHandler; } catch { }
            try { if (_pickEvents != null && _pickClearHandler != null) _pickEvents.ClearSelectionsNotify -= _pickClearHandler; } catch { }
            try { if (_pickEvents != null && _pickMateHandler != null) _pickEvents.AddMatePostNotify2 -= _pickMateHandler; } catch { }
            try { if (_pickEvents != null && _pickRegenHandler != null) _pickEvents.RegenPostNotify -= _pickRegenHandler; } catch { }

            UnhookPickMouse();
            HideCurrentCallout();

            // _pickEvents is the same wrapper as _pickModel: release once, after unhooking.
            ComRelease.Release(_pickModel);

            _pickEvents = null;
            _pickSelHandler = null;
            _pickDestroyHandler = null;
            _pickClearHandler = null;
            _pickMateHandler = null;
            _pickRegenHandler = null;
            _pickModel = null;
            _pickActive = false;
            _resolveAttempted.Clear();
            _advElementCache.Clear();
            _advLogged.Clear();
            _threadLogged.Clear();
            _seedLogged.Clear();
            _advReadPending = false;
        }

        // NewSelectionNotify / DestroyNotify both return int (0 = proceed normally).
        private int OnPickNewSelection()
        {
            if (!_pickActive) return 0;
            try { RefreshCalloutFromSelection(); }
            catch (Exception ex)
            {
                _log.Log("IdentificarRosca", "Assembly", LogOutcome.Error, "Pick refresh failed", ex.ToString());
            }
            return 0;
        }

        private int OnPickDestroy()
        {
            DeactivatePick();
            return 0;
        }

        private int OnPickClearSelections()
        {
            if (_pickActive) ScheduleCalloutCheck();
            return 0;
        }

        private int OnPickMateAdded(ref object mates)
        {
            if (_pickActive) ScheduleCalloutCheck();
            return 0;
        }

        private int OnPickRegenPost()
        {
            if (_pickActive) ScheduleCalloutRefresh();
            return 0;
        }

        /// <summary>
        /// Re-reads the annotated hole once a rebuild is over, so the callout follows an edit made
        /// while it is on screen — a cosmetic thread made longer, a hole resized. Deferred: SolidWorks
        /// is still inside the rebuild when it notifies. <see cref="RefreshCalloutFromSelection"/>
        /// then updates the text in place, replaces the callout or drops it, as the selection dictates.
        /// </summary>
        private void ScheduleCalloutRefresh()
        {
            if (_calloutRefreshPending || _currentCallout == null) return;
            _calloutRefreshPending = true;

            var timer = new System.Windows.Forms.Timer { Interval = 1 };
            timer.Tick += (s, e) =>
            {
                timer.Stop();
                timer.Dispose();
                _calloutRefreshPending = false;
                try
                {
                    if (_pickActive && _currentCallout != null) RefreshCalloutFromSelection();
                }
                catch (Exception ex)
                {
                    _log.Log("IdentificarRosca", "Assembly", LogOutcome.Error, "Callout refresh failed", ex.ToString());
                }
            };
            timer.Start();
        }

        /// <summary>
        /// Drops the callout once its entity is no longer selected. Deferred, and a CHECK rather than a
        /// straight hide: the notification may arrive before SolidWorks has actually cleared anything,
        /// and a clear that is immediately followed by the same entity being picked again (dragging the
        /// callout, for one) must leave the live callout alone — tearing it down mid-drag is what
        /// crashes SolidWorks (see <see cref="RefreshCalloutFromSelection"/>).
        /// </summary>
        private void ScheduleCalloutCheck()
        {
            if (_calloutCheckPending || _currentCallout == null) return;
            _calloutCheckPending = true;

            var timer = new System.Windows.Forms.Timer { Interval = 1 };
            timer.Tick += (s, e) =>
            {
                timer.Stop();
                timer.Dispose();
                _calloutCheckPending = false;
                try
                {
                    if (_pickActive && _currentCallout != null && !IsCalloutEntitySelected())
                    {
                        HideCurrentCallout();
                    }
                }
                catch (Exception ex)
                {
                    _log.Log("IdentificarRosca", "Assembly", LogOutcome.Error, "Callout check failed", ex.ToString());
                }
            };
            timer.Start();
        }

        private bool IsCalloutEntitySelected()
        {
            var model = _pickModel;
            if (model == null || _calloutEntity == null) return false;

            using (var com = new ComScope())
            {
                var selMgr = com.Track(model.SelectionManager as ISelectionMgr);
                if (selMgr == null) return false;

                int count = selMgr.GetSelectedObjectCount2(-1);
                for (int i = 1; i <= count; i++)
                {
                    var o = com.Track(Try(() => selMgr.GetSelectedObject6(i, -1)));
                    if (SameCom(o, _calloutEntity)) return true;
                }
            }
            return false;
        }

        // --- read current selection -> show/update callout ------------------------------------------

        /// <summary>
        /// Runs on EVERY selection change while pick-mode is on, so everything it touches is released
        /// through <paramref name="com"/> — a click used to strand the selection manager, the picked
        /// geometry and, through the measuring helpers, a reference per face of the body.
        ///
        /// Two references deliberately outlive the scope: the entity carrying the callout (kept in
        /// <see cref="_calloutEntity"/> and released by <see cref="HideCurrentCallout"/>), and whatever
        /// the deferred timers need — those take ownership via <c>com.Keep</c>.
        /// </summary>
        private void RefreshCalloutFromSelection()
        {
            var model = _pickModel;
            if (model == null) return;

            using (var com = new ComScope())
            {
                var selMgr = com.Track(model.SelectionManager as ISelectionMgr);
                if (selMgr == null) return;

                IFace2 face = null;
                IEdge edge = null;
                Component2 comp = null;
                int selIndex = -1;

                int count = selMgr.GetSelectedObjectCount2(-1);
                for (int i = 1; i <= count; i++)
                {
                    int t = selMgr.GetSelectedObjectType3(i, -1);
                    if (t == (int)swSelectType_e.swSelFACES)
                    {
                        var f = com.Track(selMgr.GetSelectedObject6(i, -1) as IFace2);
                        // Cylinders only: a cone (chamfer, countersink, drill tip) shows no callout.
                        if (f != null && IsCylindrical(f))
                        {
                            face = f;
                            comp = com.Track(selMgr.GetSelectedObjectsComponent4(i, -1) as Component2);
                            selIndex = i;
                            break;
                        }
                    }
                    else if (t == (int)swSelectType_e.swSelEDGES)
                    {
                        var e = com.Track(selMgr.GetSelectedObject6(i, -1) as IEdge);
                        if (e != null && IsCircular(e))
                        {
                            edge = e;
                            comp = com.Track(selMgr.GetSelectedObjectsComponent4(i, -1) as Component2);
                            selIndex = i;
                            break;
                        }
                    }
                }

                if (face == null && edge == null)
                {
                    // Selection is not hole-like -> clear the last callout so nothing stale lingers.
                    HideCurrentCallout();
                    return;
                }

                // If the same entity is already annotated, the live callout is NOT rebuilt. Rebuilding
                // it on every NewSelectionNotify tears the callout down mid-drag (with the old
                // selection-hung callout, SetCallout on the torn-down object crashed SolidWorks with an
                // AccessViolationException). Its TEXT still
                // follows the model, though (see UpdateCalloutText): a cosmetic thread changes no
                // geometry, so after editing its length SolidWorks hands back the very same face object,
                // and clicking it again used to leave the old length on screen.
                //
                // Releasing this click's reference is safe even here: _calloutEntity holds one of its
                // own from the click that created it, and each acquisition is counted separately.
                // selOwner is the tracked reference behind selEnt (casting an RCW to another interface
                // hands back the same wrapper); keeping THAT is what stops the scope releasing it.
                object selOwner = (object)edge ?? face;
                IEntity selEnt = (edge as IEntity) ?? (face as IEntity);
                bool sameEntity = _currentCallout != null && _calloutEntity != null && selEnt != null
                                  && SameCom(_calloutEntity, selEnt);

                // A circular EDGE shows its own Ø and nothing else — pure geometry, so a lightweight
                // component needs no resolving. Only a cylindrical FACE is described in full.
                HoleDescription desc;
                if (edge != null)
                {
                    desc = HoleDescription.Diameter(CircleDiameter(edge));
                }
                else
                {
                    // A lightweight component exposes geometry but no feature tree, so the thread can never
                    // be read. Resolve it automatically (deferred — see ScheduleResolve) and annotate after.
                    if (!sameEntity && IsComponentLightweight(comp))
                    {
                        HideCurrentCallout();
                        ScheduleResolve(com.Keep(comp), face); // ScheduleResolve owns comp from here on
                        return;
                    }
                    desc = DescribeHole(com, face, comp);
                }

                if (sameEntity)
                {
                    if (desc == null || desc.Lines.Count == 0 || UpdateCalloutText(desc)) return;
                    // The number of rows changed (a thread added or removed): a callout cannot grow or
                    // shrink, so it is replaced. Never during a drag — the text does not change then.
                }

                if (desc == null || desc.Lines.Count == 0)
                {
                    HideCurrentCallout();
                    return;
                }

                // The entity outlives this scope: it is compared against the next selection, and
                // HideCurrentCallout gives the reference back when the callout is replaced.
                var pick = Try(() => selMgr.GetSelectionPoint2(selIndex, -1)) as double[];
                com.Keep(selOwner);
                ShowCallout(pick, selEnt, desc);
            }
        }

        // ---- description ---------------------------------------------------------------------------

        /// <summary>
        /// What the callout shows, kept deliberately short: a THREADED stretch shows its designation
        /// (with the pitch whenever the designation carries one) and its length; anything else — a plain
        /// bore, a counterbore, a countersink, a clearance hole — only its diameter. There is no
        /// "para rosca" any more: guessing which screw a clearance hole was meant for was wrong too often.
        /// </summary>
        private sealed class HoleDescription
        {
            // Each entry is "Label|Value".
            public readonly List<string> Lines = new List<string>();

            // A STRAIGHT TAPPED HOLE (not a pipe / tapered tap, not the outside of a shaft): gets the
            // length of its tap-drill bore added below the thread length once described (see
            // DescribeHole) — how long a screw the hole can take.
            public bool StraightTap { get; private set; }

            public void Add(string label, string value)
            {
                Lines.Add(label + "|" + (value ?? string.Empty));
            }

            public static HoleDescription Thread(string designation, string length, bool straightTap = false)
            {
                var d = new HoleDescription { StraightTap = straightTap };
                d.Add("Rosca", designation);
                if (!string.IsNullOrEmpty(length)) d.Add("Longitud de rosca", length);
                return d;
            }

            /// <summary>
            /// Null when there is no diameter to show, so the caller hides the callout. The outside of a
            /// shaft is not a hole, so it is labelled as a plain diameter.
            /// </summary>
            public static HoleDescription Hole(double diameter, bool external = false)
            {
                if (diameter <= 0) return null;
                var d = new HoleDescription();
                d.Add(external ? "Diámetro" : "Agujero", "Ø" + Mm(diameter));
                return d;
            }

            /// <summary>The Ø of a clicked circular edge; null when there is none.</summary>
            public static HoleDescription Diameter(double diameter)
            {
                if (diameter <= 0) return null;
                var d = new HoleDescription();
                d.Add("Diámetro", "Ø" + Mm(diameter));
                return d;
            }
        }

        /// <summary>
        /// Thread length, always as a number: the blind depth or — on a thread that runs through — the
        /// <paramref name="measured"/> length of the threaded stretch, since the thread then covers it
        /// all. Only a blind depth is taken from the data: a blind tap's bore is drilled deeper than the
        /// thread, so measuring it would overstate the length. "Pasante" is the last resort, for a
        /// through thread whose stretch could not be measured; null when nothing is known.
        /// </summary>
        private static string ThreadLength(double depth, bool through, double measured)
        {
            if (through) return measured > 0 ? Mm(measured) : "Pasante";
            return depth > 0 ? Mm(depth) : null;
        }

        /// <summary>Axial length of a cylindrical / conical face (metres), or 0.</summary>
        private static double FaceLength(IFace2 face)
        {
            double[] axis = HoleAxis(face);
            double tMin, tMax;
            if (axis == null || !FaceAxialExtent(face, axis, out tMin, out tMax)) return 0;
            return tMax - tMin;
        }

        /// <summary>
        /// Designation of a thread. The SIZE goes first: it is the bare designation with its pitch
        /// ("M8x1.25"), while the callout tends to append the tolerance class and the depth, which have
        /// a row of their own. The callout is the fallback for a thread with no standard size.
        /// </summary>
        private static string ThreadName(string size, string callout)
        {
            if (!string.IsNullOrWhiteSpace(size)) return size.Trim();
            return !string.IsNullOrWhiteSpace(callout) ? callout.Trim() : null;
        }

        private static string ThreadName(ThreadMatch t)
        {
            return t != null ? ThreadName(t.Size, t.Callout) : null;
        }

        /// <summary>
        /// Decides WHICH feature holds the hole's data before describing it.
        ///
        /// A matriz (pattern) or a simetría repeats a hole, and every instance it creates belongs to the
        /// MATRIZ: the clicked face's owner is "MatrizLineal1", whose definition is not a hole of any
        /// kind, so the thread would be lost and only the measured bore reported — an M8 tapped hole
        /// reading "Ø6,8". The original operation the matriz repeats is recovered (see
        /// <see cref="SeedHoleFeature"/>) and used as the source of the data, while the OWNER stays the
        /// reference for everything measured off the model: the instance in front of the user is what
        /// carries the real geometry.
        /// </summary>
        private HoleDescription DescribeHole(ComScope com, IFace2 face, Component2 comp)
        {
            IFeature owner = com.Track(face != null ? face.GetFeature() as IFeature : null);
            string ownerType = owner != null ? Safe(() => owner.GetTypeName2()) : null;
            bool patterned = IsPatternType(ownerType);
            IFeature seed = patterned ? com.Track(SeedHoleFeature(owner, face)) : null;

            var desc = DescribeHoleCore(com, face, comp, owner, seed ?? owner, patterned);

            // A straight tapped hole also shows how deep its tap-drill bore goes — the longest screw it
            // can take. MEASURED, so a Hole Wizard tap, an advanced hole and a cut threaded by hand all
            // read alike, and a blind tap's bore (drilled deeper than the thread) shows its real depth.
            if (desc != null && desc.StraightTap)
            {
                double len = TapDrillLength(face);
                if (len > 0) desc.Add("Profundidad máxima", Mm(len));
            }
            return desc;
        }

        // ---- length of the tap-drill bore of a tapped hole ----------------------------------------

        // Two stretches of the same hole closer than this along the axis are one (metres).
        private const double Touching = 1e-5;

        private sealed class BoreFace
        {
            public IFace2 Face;
            public bool Cone;
            public double Dia;     // metres, cylinders only
            public double TMin;    // axial extent, metres
            public double TMax;
            public bool Clicked;
        }

        /// <summary>
        /// Axial length (metres) of the tap-drill bore of the tapped hole whose threaded face was clicked,
        /// or 0: the cylinders of the clicked face's diameter — the narrowest Ø of the tapped stretch —
        /// from the near end of the first to the far end of the last, so a bore cut in two by a cross
        /// hole still measures end to end. The drill tip (cone) never counts, and neither does a
        /// narrower hole carrying on past the tap drill: no screw goes into that one.
        ///
        /// Which faces make up "the hole": the inside faces of the body sharing the clicked face's axis,
        /// in runs of stretches that touch along it (countersink -> bore -> drill tip). Two runs with a
        /// gap between them are the SAME hole only when the faces bordering the gap share a neighbour —
        /// the wall of the cross hole (or of the tube's bore) that cut it in two. Anything else is two
        /// holes that merely line up, like the tapped centre holes at both ends of a shaft — without
        /// that test one of them would read the whole length of the shaft.
        /// </summary>
        private static double TapDrillLength(IFace2 face)
        {
            double drill = CylinderDiameter(face);
            double[] axis = HoleAxis(face);
            if (drill <= 0 || axis == null) return 0;

            var coaxial = CoaxialFaces(face, axis);
            try
            {
                var segs = new List<BoreFace>();
                foreach (var f in coaxial)
                {
                    if (IsExternalFace(f) == true) continue; // the outside of a shaft drilled along its axis
                    var s = MeasureSegment(f, axis);
                    if (s == null) continue;
                    segs.Add(new BoreFace
                    {
                        Face = f,
                        Cone = s.Cone,
                        Dia = s.Cone ? 0 : s.DiaMax,
                        TMin = s.TMin,
                        TMax = s.TMax,
                        Clicked = SameFace(face, f)
                    });
                }
                if (segs.Count == 0) return 0;
                segs.Sort((x, y) => x.TMin.CompareTo(y.TMin));

                var runs = new List<List<BoreFace>>();
                double runEnd = double.MinValue;
                foreach (var s in segs)
                {
                    if (runs.Count == 0 || s.TMin > runEnd + Touching)
                    {
                        runs.Add(new List<BoreFace>());
                        runEnd = s.TMax;
                    }
                    runs[runs.Count - 1].Add(s);
                    if (s.TMax > runEnd) runEnd = s.TMax;
                }

                int k = runs.FindIndex(r => r.Exists(s => s.Clicked));
                if (k < 0) return 0;

                int first = k, last = k;
                while (first > 0 && Bridged(Top(runs[first - 1]), Bottom(runs[first]), drill)) first--;
                while (last < runs.Count - 1 && Bridged(Top(runs[last]), Bottom(runs[last + 1]), drill)) last++;

                double tMin = double.MaxValue, tMax = double.MinValue;
                for (int i = first; i <= last; i++)
                {
                    foreach (var s in runs[i])
                    {
                        if (s.Cone || Math.Abs(s.Dia - drill) > SameDiameter) continue;
                        if (s.TMin < tMin) tMin = s.TMin;
                        if (s.TMax > tMax) tMax = s.TMax;
                    }
                }
                return tMax > tMin ? tMax - tMin : 0;
            }
            finally { ComRelease.ReleaseAll(coaxial); }
        }

        /// <summary>
        /// Whether the gap between two runs is just a cross hole cutting ONE bore in two: on both sides
        /// the tap-drill bore itself carries on — no drill tip, which would mean that drilling ended
        /// there — cut by the same operation, and one face (the cross hole's wall) touches both pieces.
        /// Two tapped holes drilled from opposite sides of a tube both break into its bore, so they do
        /// share a neighbour; their drill tips are what keeps them apart.
        /// </summary>
        private static bool Bridged(BoreFace below, BoreFace above, double drill)
        {
            if (below.Cone || above.Cone) return false;
            if (Math.Abs(below.Dia - drill) > SameDiameter || Math.Abs(above.Dia - drill) > SameDiameter) return false;
            if (!SameOwner(below.Face, above.Face)) return false;
            return ShareNeighbour(below.Face, above.Face);
        }

        private static bool SameOwner(IFace2 a, IFace2 b)
        {
            using (var com = new ComScope())
            {
                var fa = com.Track(Try(() => a.GetFeature()) as IFeature);
                var fb = com.Track(Try(() => b.GetFeature()) as IFeature);
                if (fa == null || fb == null) return false;
                if (SameCom(fa, fb)) return true;
                string na = Safe(() => fa.Name);
                return !string.IsNullOrEmpty(na) && string.Equals(na, Safe(() => fb.Name), StringComparison.Ordinal);
            }
        }

        private static BoreFace Top(List<BoreFace> run)
        {
            BoreFace top = run[0];
            foreach (var s in run) if (s.TMax > top.TMax) top = s;
            return top;
        }

        private static BoreFace Bottom(List<BoreFace> run)
        {
            BoreFace bottom = run[0];
            foreach (var s in run) if (s.TMin < bottom.TMin) bottom = s;
            return bottom;
        }

        /// <summary>Whether two faces have a common neighbour (a face sharing an edge with both).</summary>
        private static bool ShareNeighbour(IFace2 a, IFace2 b)
        {
            using (var com = new ComScope())
            {
                var around = Neighbours(com, a);
                if (around.Count == 0) return false;

                foreach (var n in Neighbours(com, b))
                {
                    foreach (var m in around)
                    {
                        if (SameFace(n, m)) return true;
                    }
                }
                return false;
            }
        }

        /// <summary>Faces sharing an edge with <paramref name="face"/>; references owned by <paramref name="com"/>.</summary>
        private static List<IFace2> Neighbours(ComScope com, IFace2 face)
        {
            var list = new List<IFace2>();
            var edges = com.TrackAll(Try(() => face.GetEdges()) as object[]);
            if (edges == null) return list;

            foreach (var o in edges)
            {
                var e = o as IEdge;
                if (e == null) continue;
                var faces = com.TrackAll(Try(() => e.GetTwoAdjacentFaces2()) as object[]);
                if (faces == null) continue;
                foreach (var fo in faces)
                {
                    var f = fo as IFace2;
                    if (f != null && !SameFace(f, face)) list.Add(f);
                }
            }
            return list;
        }

        private HoleDescription DescribeHoleCore(ComScope com, IFace2 face, Component2 comp,
                                                 IFeature owner, IFeature data, bool patterned)
        {
            object def = null;
            if (data != null)
            {
                try { def = com.Track(data.GetDefinition()); } catch { def = null; }
            }

            var wiz = def as IWizardHoleFeatureData2;
            if (wiz != null)
            {
                var d = FromWizard(wiz, face);
                if (d != null) return d;
            }

            var adv = def as IAdvancedHoleFeatureData;
            if (adv != null)
            {
                var d = FromAdvancedHole(com, owner, data, face, comp);
                if (d != null) return d;
            }

            var thread = def as ICosmeticThreadFeatureData;
            if (thread != null)
            {
                var d = FromThread(thread, face);
                if (d != null) return d;
            }

            // A cone with no feature data behind it — a countersink cut by hand, the head of a
            // countersunk screw — is never the thread: just its widest diameter.
            double boreDia = CylinderDiameter(face); // metres, 0 when not a cylinder
            bool? external = IsExternalFace(face);
            if (boreDia <= 0)
            {
                return HoleDescription.Hole(FaceDiameter(face), external == true);
            }

            // A cosmetic thread added by hand to a plain cut hangs UNDER that cut in the tree, so it is
            // looked up from the clicked face's OWN feature and tied back to that face. `plain` comes
            // back true when the feature's threads were all identified and NONE of them is this hole's:
            // the hole is then genuinely unthreaded, and the part-wide scan must not run and lend it the
            // thread of the hole next to it.
            //
            // Never on a COPY (matriz / simetría): its threads hang from the original operation, already
            // searched above, and the part-wide scan matches by diameter alone — which is how a plain Ø3
            // copy used to read "M3" just because an M3 thread exists somewhere else in the part.
            //
            // The same goes for the OUTSIDE of a shaft: a thread cut on a boss is a cosmetic thread too,
            // and `external` keeps the two kinds apart (see ThreadFitsFace).
            bool plain;
            var scoped = FindThreadOnFace(data, face, boreDia, patterned, external, out plain);
            var match = scoped ?? (plain || patterned ? null : FindCosmeticThreadByDiameter(comp, face, boreDia, external));
            string name = ThreadName(match);

            if (name != null && ThreadFitsFace(match, boreDia, external))
            {
                return HoleDescription.Thread(name, ThreadLength(match.Depth, match.Through, FaceLength(face)),
                                              match.StraightInternal);
            }

            return HoleDescription.Hole(boreDia, external == true);
        }

        /// <summary>
        /// Whether the cylindrical / conical face is the OUTSIDE of a boss (a shaft, a stud) rather
        /// than the wall of a hole: its face normal — which points out of the material — points away
        /// from the axis. Null when it cannot be told.
        ///
        /// The surface normal SolidWorks reports for a cylinder or a cone always points away from its
        /// axis; <see cref="IFace2.FaceInSurfaceSense"/> then comes back TRUE on a hole and FALSE on a
        /// boss (checked on a live model: every bore true, the outer Ø of a revolved shaft false). Both
        /// are combined, rather than trusting the flag alone, so a surface oriented the other way still
        /// reads right.
        /// </summary>
        private static bool? IsExternalFace(IFace2 face)
        {
            double[] axis = HoleAxis(face);
            double[] pt = FacePoint(face);
            if (axis == null || pt == null) return null;

            using (var com = new ComScope())
            {
                var surf = com.Track(Try(() => face.GetSurface()) as ISurface);
                var ev = surf != null ? Try(() => surf.EvaluateAtPoint(pt[0], pt[1], pt[2])) as double[] : null;
                if (ev == null || ev.Length < 3) return null; // [nx,ny,nz, dir1.., dir2.., k1, k2]

                // Radial direction at the point: from the axis out to the point.
                double vx = pt[0] - axis[0], vy = pt[1] - axis[1], vz = pt[2] - axis[2];
                double t = vx * axis[3] + vy * axis[4] + vz * axis[5];
                double rx = vx - t * axis[3], ry = vy - t * axis[4], rz = vz - t * axis[5];

                double radial = ev[0] * rx + ev[1] * ry + ev[2] * rz;
                if (Math.Abs(radial) < 1e-12) return null;

                bool sense;
                try { sense = face.FaceInSurfaceSense(); } catch { return null; }
                return sense ? radial < 0 : radial > 0;
            }
        }

        /// <summary>
        /// Final check that a thread really is the clicked face's.
        ///
        /// INSIDE (a tapped hole, <c>DiameterType</c> = major): the bore is cut at the tap drill, always
        /// NARROWER than the nominal diameter; a bore wider than nominal is clearance for a screw of that
        /// size — a plain hole.
        ///
        /// OUTSIDE (a threaded shaft, <c>DiameterType</c> = minor): the thread stores its MINOR diameter,
        /// while the cylinder is modelled at the major one — a Ø22 shaft carrying an M22 thread reads
        /// Ø19,25 — so the face is compared against the major diameter instead (see
        /// <see cref="MajorDiameter"/>).
        ///
        /// A thread of the other kind never fits: the outside of a hollow shaft is not its tapped bore.
        /// </summary>
        private static bool ThreadFitsFace(ThreadMatch m, double faceDia, bool? external)
        {
            if (m == null) return false;
            if (external.HasValue && external.Value != m.External) return false;
            if (m.NominalDia <= 0 || faceDia <= 0) return true;

            if (m.External)
            {
                double major = MajorDiameter(m);
                return Math.Abs(faceDia - major) <= major * 0.06 + 0.0001;
            }
            return faceDia <= m.NominalDia * 1.02;
        }

        /// <summary>
        /// Loose filter of the DIAMETER-ONLY searches, before the nearest candidate is chosen. On a hole
        /// it is the old tolerance only — the modelled bore is the tap drill, up to a quarter narrower
        /// than nominal — and deliberately NOT the "wider than nominal" rule: that one runs afterwards,
        /// on the winner (<see cref="ThreadFitsFace"/>), so a Ø6,6 clearance hole still picks M6 as the
        /// nearest and is then reported plain, instead of skipping M6 and settling on some M8.
        /// </summary>
        private static bool IsThreadCandidate(ThreadMatch m, double faceDia, bool? external)
        {
            if (m == null) return false;
            if (external.HasValue && external.Value != m.External) return false;
            if (m.NominalDia <= 0 || faceDia <= 0) return true;
            if (m.External) return ThreadFitsFace(m, faceDia, external);
            return Math.Abs(m.NominalDia - faceDia) <= faceDia * 0.25 + 0.0005;
        }

        /// <summary>
        /// How far a thread is from the clicked diameter, to choose between several candidates: the
        /// nominal diameter on a hole (as it has always been), the major diameter on a shaft.
        /// </summary>
        private static double ThreadCost(ThreadMatch m, double faceDia)
        {
            if (m == null || faceDia <= 0 || m.NominalDia <= 0) return 0;
            return Math.Abs((m.External ? MajorDiameter(m) : m.NominalDia) - faceDia);
        }

        /// <summary>
        /// Major (nominal) diameter of an external thread, in metres. A metric designation states it
        /// outright ("M22", "M22x1.5" -> 22 mm); anything else is estimated from the minor diameter
        /// the thread stores — major ≈ 1.15 × minor across the common coarse sizes.
        /// </summary>
        private static double MajorDiameter(ThreadMatch m)
        {
            double mm = MetricNominalMm(m.Size);
            if (mm <= 0) mm = MetricNominalMm(m.Callout);
            return mm > 0 ? mm / 1000.0 : m.NominalDia * 1.15;
        }

        private static readonly System.Text.RegularExpressions.Regex MetricSize =
            new System.Text.RegularExpressions.Regex(@"^\s*M\s*(\d+(?:[.,]\d+)?)",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        /// <summary>Nominal Ø in mm of a metric designation ("M22x2.5" -> 22), or 0.</summary>
        private static double MetricNominalMm(string designation)
        {
            if (string.IsNullOrEmpty(designation)) return 0;
            var mt = MetricSize.Match(designation);
            if (!mt.Success) return 0;
            double v;
            return double.TryParse(mt.Groups[1].Value.Replace(',', '.'), NumberStyles.Float,
                                   CultureInfo.InvariantCulture, out v) ? v : 0;
        }

        private static HoleDescription FromThread(ICosmeticThreadFeatureData c, IFace2 face)
        {
            string name = ThreadName(Safe(() => c.Size), Safe(() => c.ThreadCallout));
            if (name == null) return null;
            bool straightTap = IsCylindrical(face) && SafeI(() => c.DiameterType)
                               == (int)swCosmeticThreadDiameterType_e.swCosmeticThread_MajorDiameter;
            return HoleDescription.Thread(name,
                ThreadLength(SafeD(() => c.BlindDepth), IsThroughThread(c), FaceLength(face)), straightTap);
        }

        /// <summary>
        /// The cosmetic thread runs to the end of its face (<see cref="swCosmeticEndConditions_e"/>):
        /// "pasante", or "hasta siguiente" — which stops at the next face, i.e. where the threaded
        /// stretch ends. Either way its length is MEASURED: <c>BlindDepth</c> keeps the last blind
        /// value typed in, so reading it after switching to "hasta siguiente" showed a stale length.
        /// </summary>
        private static bool IsThroughThread(ICosmeticThreadFeatureData c)
        {
            int end = SafeI(() => c.EndCondition);
            return end == (int)swCosmeticEndConditions_e.swEndConditionThrough
                || end == (int)swCosmeticEndConditions_e.swEndConditionBlindUptoNext;
        }

        /// <summary>
        /// Hole Wizard. Only the tap types are threads; taladro, refrentado, avellanado and ranura are
        /// plain holes and show the diameter of the face that was clicked. On a tap the thread is the
        /// bore (the cone, on a pipe tap); clicking its countersink or the drill tip reads that face's
        /// diameter instead.
        /// </summary>
        private static HoleDescription FromWizard(IWizardHoleFeatureData2 w, IFace2 face)
        {
            int type = SafeI(() => w.Type);
            // The hole TYPE decides, and only an unknown type falls back to the cosmetic-thread setting.
            bool threaded = ThreadedByHoleType(type)
                            ?? (SafeI(() => w.CosmeticThreadType) != (int)swWzdHoleCosmeticThreadTypes_e.swCosmeticThreadNone);
            string fastener = Safe(() => w.FastenerSize);   // e.g. "M8x1.25" (includes the pitch)

            if (threaded && !string.IsNullOrWhiteSpace(fastener) && IsThreadFace(face, type))
            {
                int end = SafeI(() => w.ThreadEndCondition);
                bool through = end == (int)swWzdHoleThreadEndCondition_e.swEndThreadTypeTHROUGH_ALL
                            || end == (int)swWzdHoleThreadEndCondition_e.swEndThreadTypeTHROUGH_NEXT;
                return HoleDescription.Thread(fastener.Trim(),
                    ThreadLength(SafeD(() => w.ThreadDepth), through, FaceLength(face)),
                    IsCylindrical(face) && !IsPipeTap(type));
            }

            double dia = FaceDiameter(face);
            if (dia <= 0)
            {
                dia = FirstPositive(SafeD(() => w.HoleDiameter),
                                    SafeD(() => w.ThruHoleDiameter),
                                    SafeD(() => w.Diameter),
                                    SafeD(() => w.TapDrillDiameter));
            }
            return HoleDescription.Hole(dia);
        }

        /// <summary>
        /// Whether the clicked face of a tapped Hole Wizard hole is the threaded stretch: the bore, or
        /// the cone of a pipe tap (a tapered thread). Any other cone is a countersink or the drill tip.
        /// </summary>
        private static bool IsThreadFace(IFace2 face, int wizardType)
        {
            if (face == null || IsCylindrical(face)) return true;
            return IsPipeTap(wizardType);
        }

        /// <summary>A Hole Wizard pipe tap: a TAPERED thread, the only tap that is not straight.</summary>
        private static bool IsPipeTap(int wizardType)
        {
            string name = null;
            try { name = Enum.GetName(typeof(swWzdHoleTypes_e), wizardType); } catch { }
            return name != null && name.IndexOf("PipeTap", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>
        /// Whether a Hole Wizard <see cref="swWzdHoleTypes_e"/> CUTS a thread. "Refrentado",
        /// "Avellanado", "Taladro" and "Ranura" are plain holes; only the tap variants are a thread.
        /// Matched by enum NAME because the tap
        /// variants are scattered across the enum. Null when the value is not a known member, so the
        /// caller can fall back to the cosmetic-thread setting.
        /// </summary>
        private static bool? ThreadedByHoleType(int wizardType)
        {
            string name = null;
            try { name = Enum.GetName(typeof(swWzdHoleTypes_e), wizardType); } catch { }
            if (string.IsNullOrEmpty(name)) return null;
            return ContainsTap(name);
        }

        /// <summary>
        /// "Tap" as a whole word: a "...TaperedTap" is a tap, a "...TaperedHole" is a conical DRILLED
        /// hole and must not be read as one.
        /// </summary>
        private static bool ContainsTap(string name)
        {
            int i = 0;
            while ((i = name.IndexOf("Tap", i, StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                if (!name.Substring(i + 3).StartsWith("er", StringComparison.OrdinalIgnoreCase)) return true;
                i += 3;
            }
            return false;
        }

        // ---- "Taladro avanzado" --------------------------------------------------------------------

        /// <summary>
        /// One element of an advanced-hole stack. Snapshotted into plain data because the COM element
        /// objects stop reporting as soon as the feature releases selection access, and because the same
        /// list is reused on every click — nothing here is mutated by the matching.
        /// </summary>
        private sealed class AdvElement
        {
            public int Order;          // 0-based position inside its own side stack, outside -> inside
            public bool FarSide;
            public int Type;           // swAdvWzdGeneralHoleTypes_e
            public string Size;        // designation as SolidWorks writes it, e.g. "M8x1.25"
            public double Diameter;    // metres
            public double BlindDepth;  // metres, 0 when not blind
            public int EndCondition;   // swEndConditions_e

            public bool Tapped
            {
                get
                {
                    return Type == (int)swAdvWzdGeneralHoleTypes_e.swAdvWzdStraightTap
                        || Type == (int)swAdvWzdGeneralHoleTypes_e.swAdvWzdTaperTap;
                }
            }

            /// <summary>True when this element cuts a CONICAL face instead of a cylindrical one.</summary>
            public bool Conical
            {
                get
                {
                    return Type == (int)swAdvWzdGeneralHoleTypes_e.swAdvWzdCounterSink
                        || Type == (int)swAdvWzdGeneralHoleTypes_e.swAdvWzdTaperTap;
                }
            }
        }

        /// <summary>One cylindrical / conical stretch of a hole, measured from the model.</summary>
        private sealed class HoleSegment
        {
            public bool Cone;
            public double DiaMax;      // metres (the widest end, on a cone)
            public double TMin;        // axial extent, metres
            public double TMax;
            public bool Clicked;
            public AdvElement El;      // stack element that cut it, null when unmatched
            public ThreadMatch Thread; // cosmetic thread cutting this stretch, null when plain
        }

        /// <summary>
        /// "Taladro avanzado": a STACK of elements (counterbore / countersink / straight bore / straight
        /// or tapered tap), each one cutting its own face.
        ///
        /// Two sources are combined. <see cref="IAdvancedHoleFeatureData.GetNearSideElements"/> /
        /// <c>GetFarSideElements</c> give WHAT was drilled: the designation of every element
        /// (<see cref="IAdvancedHoleElementData.Size"/> = "M8x1.25"), its type and its end condition,
        /// in stack order. The geometry gives WHERE: the coaxial faces the feature cut, measured and
        /// ordered along the axis, one per element, with the clicked one flagged. Position — which
        /// element the user actually clicked — comes from matching those two ORDERED lists
        /// (<see cref="MatchElementsByPosition"/>), not from guessing by diameter.
        ///
        /// When the elements cannot be read the clicked stretch is still described from the model,
        /// with its thread recovered from the feature's own cosmetic threads. Only the CLICKED stretch
        /// is shown: its thread, or its diameter.
        /// </summary>
        private HoleDescription FromAdvancedHole(ComScope com, IFeature owner, IFeature data,
                                                 IFace2 face, Component2 comp)
        {
            // Measured against the face's OWN feature (the matriz, on a patterned instance) and read from
            // the feature that defines the hole (its seed): the stretches in front of the user belong to
            // the instance, the element stack only exists on the original.
            var segs = MeasureHoleStack(owner, face);
            if (segs.Count == 0) return null;

            var els = GetAdvancedElements(com, data, face, comp);
            if (els.Count > 0) MatchElementsByPosition(segs, els);

            var threads = CollectThreads(data);
            MatchThreadsToSegments(segs, threads);

            HoleSegment hit = null;
            foreach (var s in segs)
            {
                if (s.Clicked) { hit = s; break; }
            }
            if (hit == null) hit = segs[0];

            // The element's own designation wins: it is what the hole was DEFINED with. The cosmetic
            // thread is the fallback for when the element stack could not be read.
            var el = hit.El;
            if (el != null)
            {
                if (el.Tapped && !string.IsNullOrWhiteSpace(el.Size))
                {
                    return HoleDescription.Thread(el.Size.Trim(), ElementLength(el, threads, hit.TMax - hit.TMin),
                        el.Type == (int)swAdvWzdGeneralHoleTypes_e.swAdvWzdStraightTap && !hit.Cone);
                }
            }
            else
            {
                string name = ThreadName(hit.Thread);
                if (name != null)
                {
                    return HoleDescription.Thread(name,
                        ThreadLength(hit.Thread.Depth, hit.Thread.Through, hit.TMax - hit.TMin),
                        hit.Thread.StraightInternal && !hit.Cone);
                }
            }

            return HoleDescription.Hole(hit.DiaMax);
        }

        /// <summary>
        /// Thread length of a tapped element. The cosmetic thread the element created knows it best (the
        /// one of the same nominal Ø); without it, the element's own end condition is used.
        /// <paramref name="measured"/> is the length of the stretch, for a thread that runs through.
        /// </summary>
        private static string ElementLength(AdvElement el, List<ThreadMatch> threads, double measured)
        {
            ThreadMatch best = null;
            double bestCost = double.MaxValue;
            if (el.Diameter > 0)
            {
                foreach (var t in threads)
                {
                    if (t.NominalDia <= 0) continue;
                    double cost = Math.Abs(t.NominalDia - el.Diameter);
                    if (cost > el.Diameter * 0.05 || cost >= bestCost) continue;
                    bestCost = cost;
                    best = t;
                }
            }
            if (best != null) return ThreadLength(best.Depth, best.Through, measured);

            bool through = el.EndCondition == (int)swEndConditions_e.swEndCondThroughAll
                        || el.EndCondition == (int)swEndConditions_e.swEndCondThroughAllBoth
                        || el.EndCondition == (int)swEndConditions_e.swEndCondThroughNext;
            bool blind = el.EndCondition == (int)swEndConditions_e.swEndCondBlind;
            return ThreadLength(blind ? el.BlindDepth : 0, through, measured);
        }

        private static string TypeNameEs(int type)
        {
            switch (type)
            {
                case (int)swAdvWzdGeneralHoleTypes_e.swAdvWzdCounterBore: return "Caja";
                case (int)swAdvWzdGeneralHoleTypes_e.swAdvWzdCounterSink: return "Avellanado";
                case (int)swAdvWzdGeneralHoleTypes_e.swAdvWzdStraightTap: return "Rosca";
                case (int)swAdvWzdGeneralHoleTypes_e.swAdvWzdTaperTap: return "Rosca cónica";
                default: return "Agujero";
            }
        }

        /// <summary>
        /// Joins the measured stretches to the feature's own cosmetic threads by diameter, best fit
        /// first, one thread per stretch. The bore is cut at the tap-drill size, always SMALLER than the
        /// nominal diameter the thread declares, hence the one-sided tolerance. Only used for stretches
        /// no element claimed.
        /// </summary>
        private static void MatchThreadsToSegments(List<HoleSegment> segs, List<ThreadMatch> threads)
        {
            if (threads.Count == 0) return;

            var used = new HashSet<ThreadMatch>();
            while (true)
            {
                HoleSegment bestSeg = null;
                ThreadMatch bestTh = null;
                double bestCost = double.MaxValue;

                foreach (var s in segs)
                {
                    if (s.Thread != null || s.El != null || s.DiaMax <= 0) continue;
                    foreach (var t in threads)
                    {
                        if (t.NominalDia <= 0 || used.Contains(t)) continue;

                        double gap = t.NominalDia - s.DiaMax;                  // > 0 on a tapped bore
                        if (gap < -t.NominalDia * 0.02) continue;              // bore wider than nominal
                        double cost = Math.Abs(gap);
                        if (cost > t.NominalDia * 0.25 + 0.0005 || cost >= bestCost) continue;

                        bestCost = cost;
                        bestSeg = s;
                        bestTh = t;
                    }
                }

                if (bestSeg == null) return;
                bestSeg.Thread = bestTh;
                used.Add(bestTh);
            }
        }

        /// <summary>
        /// Every cosmetic thread the feature keeps underneath itself — an advanced hole (like a hole
        /// wizard) creates one per tapped element — read WITHOUT touching
        /// <see cref="IAdvancedHoleFeatureData"/>, so the model is never rolled back and the live
        /// selection and callout survive. The whole sub-tree is walked because the thread can hang one
        /// or two levels down, and each sub-feature is probed by CAST: they are not all named
        /// "CosmeticThread".
        /// </summary>
        private static List<ThreadMatch> CollectThreads(IFeature feat)
        {
            var list = new List<ThreadMatch>();
            CollectThreadsInto(list, feat, 0);
            return list;
        }

        private static void CollectThreadsInto(List<ThreadMatch> into, IFeature feat, int depth)
        {
            if (feat == null || depth > 4) return;

            var sub = Try(() => feat.GetFirstSubFeature()) as IFeature;
            while (sub != null)
            {
                var cur = sub;

                object def = null;
                try { def = cur.GetDefinition(); } catch { }
                var data = def as ICosmeticThreadFeatureData;
                if (data != null)
                {
                    double nominal = SafeD(() => data.Diameter);
                    if (nominal > 0) into.Add(ToMatch(data, nominal));
                }
                else
                {
                    CollectThreadsInto(into, cur, depth + 1);
                }

                sub = Try(() => cur.GetNextSubFeature()) as IFeature;
                ComRelease.Release(def);
                ComRelease.Release(cur);
            }
        }

        // ---- advanced-hole elements ----------------------------------------------------------------

        /// <summary>
        /// The feature's element stacks. Tried FIRST without <c>AccessSelections</c>: when SolidWorks
        /// serves the arrays straight away nothing is disturbed and the data is fresh on every click.
        /// Only when that returns nothing is the read DEFERRED to
        /// <see cref="ScheduleAdvancedRead"/>, which pays for AccessSelections (it rolls the part back,
        /// drops the selection and tears the callout down) exactly once per hole and caches the result.
        /// </summary>
        private List<AdvElement> GetAdvancedElements(ComScope com, IFeature feat, IFace2 face, Component2 comp)
        {
            string key = AdvCacheKey(feat, comp);
            List<AdvElement> cached;
            if (key != null && _advElementCache.TryGetValue(key, out cached)) return cached;

            object def = Try(() => feat.GetDefinition());
            List<AdvElement> direct;
            try { direct = ReadElements(def as IAdvancedHoleFeatureData); }
            finally { ComRelease.Release(def); }

            if (direct.Count > 0)
            {
                LogElements(key, "lectura directa", direct);
                return direct;
            }

            ScheduleAdvancedRead(com, key, feat, face, comp);
            return direct;
        }

        /// <summary>Writes the stack to the log once per hole, so the source of the data is traceable.</summary>
        private void LogElements(string key, string how, List<AdvElement> els)
        {
            if (key == null || !_advLogged.Add(key)) return;

            var parts = new List<string>();
            foreach (var el in els)
            {
                parts.Add((el.FarSide ? "Lejano" : "Cercano") + "[" + el.Order + "] " +
                          TypeNameEs(el.Type) + " " + el.Size + " Ø" + Mm(el.Diameter));
            }
            _log.Log("IdentificarRosca", "Assembly", LogOutcome.Success,
                "Taladro avanzado (" + how + "): " + els.Count + " elementos", string.Join(" | ", parts));
        }

        /// <summary>Both stacks as plain data. Empty when the arrays are not being served.</summary>
        private static List<AdvElement> ReadElements(IAdvancedHoleFeatureData a)
        {
            var list = new List<AdvElement>();
            if (a == null) return list;
            Snapshot(list, Try(() => a.GetNearSideElements()), false);
            Snapshot(list, Try(() => a.GetFarSideElements()), true);
            return list;
        }

        private static void Snapshot(List<AdvElement> into, object raw, bool farSide)
        {
            var arr = raw as object[];
            if (arr == null) return;

            // The elements are snapshotted into plain data right here, so none of them outlives this
            // loop and every one is given back.
            using (var com = new ComScope())
            {
                com.TrackAll(arr);

                int i = 0;
                foreach (var o in arr)
                {
                    var el = o as IAdvancedHoleElementData;
                    if (el == null) continue;
                    into.Add(new AdvElement
                    {
                        Order = i++,
                        FarSide = farSide,
                        Type = SafeI(() => el.ElementType),
                        Size = Safe(() => el.Size),
                        Diameter = SafeD(() => el.Diameter),
                        BlindDepth = SafeD(() => el.BlindDepth),
                        EndCondition = SafeI(() => el.EndCondition)
                    });
                }
            }
        }

        /// <summary>
        /// Fallback read, outside the selection notification and on a one-shot timer, because
        /// AccessSelections re-enters SolidWorks and must never run inside NewSelectionNotify. The
        /// outcome is cached even when empty: one attempt per hole, so a feature that cannot be read
        /// never rolls the model back twice. The rollback DROPS THE SELECTION, so a point on the clicked
        /// face is captured beforehand and the face is selected again afterwards.
        /// </summary>
        private void ScheduleAdvancedRead(ComScope com, string key, IFeature feat, IFace2 face, Component2 comp)
        {
            if (key == null || feat == null || _advReadPending) return;

            double[] pt = FacePoint(face);
            _advReadPending = true;

            // The callback runs after the caller's scope is gone, so the two references it needs are
            // taken out of that scope and released here instead.
            com.Keep(feat);
            com.Keep(comp);

            var timer = new System.Windows.Forms.Timer { Interval = 1 };
            timer.Tick += (s, e) =>
            {
                timer.Stop();
                timer.Dispose();
                try
                {
                    _advElementCache[key] = ReadAdvancedElementsNow(feat, comp);

                    // Drop the live callout so the rebuild is not skipped as "same entity".
                    HideCurrentCallout();
                    if (!ReselectFace(comp, pt))
                    {
                        // Selection survived the rollback -> just describe it again.
                        RefreshCalloutFromSelection();
                    }
                    // Otherwise the re-selection fires NewSelectionNotify, which rebuilds the callout.
                }
                catch (Exception ex)
                {
                    _log.Log("IdentificarRosca", "Assembly", LogOutcome.Error,
                        "Lectura de taladro avanzado falló", ex.ToString());
                }
                finally
                {
                    _advReadPending = false;
                    ComRelease.Release(feat);
                    ComRelease.Release(comp);
                }
            };
            timer.Start();
        }

        /// <summary>
        /// The AccessSelections read. The definition is re-fetched here rather than carried over from
        /// the notification, and the access is ALWAYS released — a granted access left open keeps the
        /// part rolled back and breaks every following click. Graphics and feature tree are frozen so
        /// the rollback is not drawn.
        /// </summary>
        private List<AdvElement> ReadAdvancedElementsNow(IFeature feat, Component2 comp)
        {
            var list = new List<AdvElement>();
            object def = Try(() => feat.GetDefinition());
            var a = def as IAdvancedHoleFeatureData;
            if (a == null)
            {
                ComRelease.Release(def);
                return list;
            }

            // _pickModel is the session's active document: it is NOT ours to release, so `part` is only
            // given back when it is the component's own document.
            var part = comp != null ? comp.GetModelDoc2() as IModelDoc2 : _pickModel;
            bool ownsPart = !ReferenceEquals(part, _pickModel);
            var view = _pickModel != null ? _pickModel.ActiveView as IModelView : null;
            var featMgr = part != null ? part.FeatureManager : null;

            bool graphics = true, tree = true;
            try
            {
                if (view != null) { graphics = view.EnableGraphicsUpdate; view.EnableGraphicsUpdate = false; }
                if (featMgr != null) { tree = featMgr.EnableFeatureTree; featMgr.EnableFeatureTree = false; }

                // Part context first: rolling the part back does not drag the assembly into edit mode.
                ReadStack(list, a, part, null);
                if (list.Count == 0 && comp != null) ReadStack(list, a, _pickModel, comp);
            }
            catch (Exception ex)
            {
                _log.Log("IdentificarRosca", "Assembly", LogOutcome.Error,
                    "AccessSelections del taladro avanzado falló", ex.ToString());
            }
            finally
            {
                try { if (featMgr != null) featMgr.EnableFeatureTree = tree; } catch { }
                try { if (view != null) view.EnableGraphicsUpdate = graphics; } catch { }
                ComRelease.Release(featMgr);
                ComRelease.Release(view);
                if (ownsPart) ComRelease.Release(part);
                ComRelease.Release(def);
            }

            if (list.Count > 0)
            {
                LogElements(AdvCacheKey(feat, comp), "AccessSelections", list);
            }
            else
            {
                _log.Log("IdentificarRosca", "Assembly", LogOutcome.Cancel,
                    "Taladro avanzado " + Safe(() => feat.Name) + ": sin elementos legibles");
            }

            return list;
        }

        private static void ReadStack(List<AdvElement> into, IAdvancedHoleFeatureData a, object topDoc, object comp)
        {
            try { a.AccessSelections(topDoc, comp); } catch { }
            try { Snapshot(into, Try(() => a.GetNearSideElements()), false); Snapshot(into, Try(() => a.GetFarSideElements()), true); }
            finally { try { a.ReleaseSelectionAccess(); } catch { } }
        }

        private static string AdvCacheKey(IFeature feat, Component2 comp)
        {
            string f = feat != null ? Safe(() => feat.Name) : null;
            if (string.IsNullOrEmpty(f)) return null;
            string c = comp != null ? Safe(() => comp.GetPathName()) : string.Empty;
            return c + "|" + f;
        }

        // ---- position: which element cut which stretch ----------------------------------------------

        /// <summary>
        /// Assigns elements to stretches BY POSITION. Both lists are ordered: the near-side stack runs
        /// from the face the hole starts at inwards, the far-side stack from the opposite face inwards,
        /// and <paramref name="segs"/> is sorted along the axis. Which end of the axis is the near side
        /// is not known, so both orientations are laid out and the one whose diameters agree best wins.
        /// </summary>
        private static void MatchElementsByPosition(List<HoleSegment> segs, List<AdvElement> els)
        {
            var near = SideStack(els, false);
            var far = SideStack(els, true);
            int last = segs.Count - 1;

            // Which end of the axis is the near side, and whether element 0 of a stack is the outermost
            // one, are both unstated by the API, so all four readings are laid out and scored. Ties keep
            // the natural one (near side at the low end of the axis, element 0 outermost).
            AdvElement[] best = null;
            double bestCost = double.MaxValue;

            for (int variant = 0; variant < 4; variant++)
            {
                bool flip = (variant & 1) != 0;          // near side sits at the high end of the axis
                bool inward = (variant & 2) != 0;        // element 0 is the innermost of its stack
                var n = inward ? Reversed(near) : near;
                var f = inward ? Reversed(far) : far;

                var map = new AdvElement[segs.Count];
                double cost = flip
                    ? Lay(segs, n, last, -1, map) + Lay(segs, f, 0, +1, map)
                    : Lay(segs, n, 0, +1, map) + Lay(segs, f, last, -1, map);

                if (cost >= bestCost) continue;
                bestCost = cost;
                best = map;
            }

            if (best == null) return;
            for (int i = 0; i < segs.Count; i++) segs[i].El = best[i];
        }

        private static List<AdvElement> Reversed(List<AdvElement> src)
        {
            var copy = new List<AdvElement>(src);
            copy.Reverse();
            return copy;
        }

        /// <summary>One side's elements in stack order.</summary>
        private static List<AdvElement> SideStack(List<AdvElement> els, bool farSide)
        {
            var side = new List<AdvElement>();
            foreach (var el in els)
            {
                if (el.FarSide == farSide) side.Add(el);
            }
            side.Sort((x, y) => x.Order.CompareTo(y.Order));
            return side;
        }

        /// <summary>
        /// Walks one stack over the stretches from <paramref name="start"/> in direction
        /// <paramref name="step"/>, writing the assignment into <paramref name="map"/> and returning how
        /// badly the diameters disagree. Free stretches whose shape does not fit the element (a drill
        /// tip left at the bottom of a bore, say) are stepped over.
        /// </summary>
        private static double Lay(List<HoleSegment> segs, List<AdvElement> stack, int start, int step, AdvElement[] map)
        {
            const double Unmatched = 0.01; // 10 mm of "cost" for an element no stretch took
            double cost = 0;
            int i = start;

            foreach (var el in stack)
            {
                int probe = i, skipped = 0;
                while (probe >= 0 && probe < segs.Count && skipped < 3
                       && (map[probe] != null || segs[probe].Cone != el.Conical))
                {
                    probe += step;
                    skipped++;
                }

                if (probe < 0 || probe >= segs.Count || map[probe] != null || segs[probe].Cone != el.Conical)
                {
                    cost += Unmatched;
                    continue;
                }

                map[probe] = el;
                cost += PairCost(el, segs[probe]);
                i = probe + step;
            }
            return cost;
        }

        /// <summary>
        /// How far the element's declared diameter is from the measured one. A tap declares its NOMINAL
        /// diameter while the bore is cut at the tap-drill size (~0.75-1.0 x nominal), so anything inside
        /// that band costs nothing.
        /// </summary>
        private static double PairCost(AdvElement el, HoleSegment s)
        {
            if (el.Diameter <= 0 || s.DiaMax <= 0) return 0.001;
            if (el.Tapped)
            {
                double lo = el.Diameter * 0.72, hi = el.Diameter * 1.02;
                if (s.DiaMax < lo) return lo - s.DiaMax;
                return s.DiaMax > hi ? s.DiaMax - hi : 0;
            }
            return Math.Abs(el.Diameter - s.DiaMax);
        }

        /// <summary>
        /// Every cylindrical / conical face cut by <paramref name="feat"/> that shares the clicked
        /// face's axis, measured and ordered along that axis (ascending). The clicked face is flagged.
        /// </summary>
        private static List<HoleSegment> MeasureHoleStack(IFeature feat, IFace2 face)
        {
            var segs = new List<HoleSegment>();
            double[] axis = HoleAxis(face);
            if (axis == null) return segs;

            var coaxial = CoaxialFaces(face, axis);
            try
            {
                foreach (var f in coaxial)
                {
                    // Same feature only: a different hole crossing this axis is not part of the stack.
                    var owner = Try(() => f.GetFeature());
                    bool sameFeature = feat == null || SameCom(feat, owner);
                    ComRelease.Release(owner);
                    if (!sameFeature) continue;

                    var s = MeasureSegment(f, axis);
                    if (s == null) continue;
                    s.Clicked = SameCom(face, f);
                    segs.Add(s);
                }
            }
            finally { ComRelease.ReleaseAll(coaxial); }

            segs.Sort((x, y) => x.TMin.CompareTo(y.TMin));
            return segs;
        }

        private static HoleSegment MeasureSegment(IFace2 f, double[] axis)
        {
            var s = new HoleSegment();
            if (IsConical(f))
            {
                double dMin, dMax;
                if (!ConeDiameters(f, out dMin, out dMax)) return null;
                s.Cone = true;
                s.DiaMax = dMax;
            }
            else
            {
                double dia = CylinderDiameter(f);
                if (dia <= 0) return null;
                s.DiaMax = dia;
            }

            double tMin, tMax;
            if (!FaceAxialExtent(f, axis, out tMin, out tMax))
            {
                tMin = tMax = AxialCoord(f, axis);
            }
            s.TMin = tMin;
            s.TMax = tMax;
            return s;
        }

        /// <summary>
        /// Cosmetic thread created BY this feature — an advanced hole keeps the thread of its tapped
        /// element underneath itself — whose nominal diameter matches the measured bore. The whole
        /// sub-tree is walked (the thread can hang one or two levels down) and, since this is a small
        /// scoped search, every sub-feature is probed by CAST instead of by type name: the sub-features
        /// an advanced hole creates are not all named "CosmeticThread".
        /// </summary>
        private static ThreadMatch FindThreadInFeature(IFeature feat, double boreDia, IFace2 face, double[] axis,
                                                       bool? external)
        {
            if (feat == null || boreDia <= 0) return null;

            var sub = Try(() => feat.GetFirstSubFeature()) as IFeature;
            while (sub != null)
            {
                var cur = sub;
                var hit = ThreadOf(cur, boreDia, face, axis, external)
                          ?? FindThreadInFeature(cur, boreDia, face, axis, external);
                if (hit != null)
                {
                    ComRelease.Release(cur);
                    return hit;
                }
                sub = Try(() => cur.GetNextSubFeature()) as IFeature;
                ComRelease.Release(cur);
            }
            return null;
        }

        /// <summary>
        /// The feature read as a cosmetic thread whose diameter matches the clicked face, or null when
        /// it is not a cosmetic thread / does not match (see <see cref="IsThreadCandidate"/>: a tapped
        /// bore is the tap drill, narrower than nominal; a threaded shaft is the major diameter, wider
        /// than the minor one the thread stores). A thread whose edge was read and sits on ANOTHER hole
        /// is rejected: the diameter alone cannot tell a plain Ø3 from an M3 cut at its nominal size.
        /// </summary>
        private static ThreadMatch ThreadOf(IFeature f, double boreDia, IFace2 face, double[] axis, bool? external)
        {
            object def = null;
            try { def = f.GetDefinition(); } catch { }
            try
            {
                var data = def as ICosmeticThreadFeatureData;
                if (data == null) return null;

                double nominal = SafeD(() => data.Diameter);
                if (nominal <= 0) return null;

                var m = ToMatch(data, nominal);
                if (!IsThreadCandidate(m, boreDia, external)) return null;
                if (RankThreadEdge(data, face, axis) == RankOtherHole) return null;
                return m;
            }
            finally { ComRelease.Release(def); }
        }

        private static ThreadMatch ToMatch(ICosmeticThreadFeatureData data, double nominal)
        {
            int diaType = SafeI(() => data.DiameterType);
            return new ThreadMatch
            {
                Callout = Safe(() => data.ThreadCallout),
                Size = Safe(() => data.Size),
                NominalDia = nominal,
                Depth = SafeD(() => data.BlindDepth),
                Through = IsThroughThread(data),
                External = diaType == (int)swCosmeticThreadDiameterType_e.swCosmeticThread_MinorDiameter,
                StraightInternal = diaType == (int)swCosmeticThreadDiameterType_e.swCosmeticThread_MajorDiameter
            };
        }

        // ---- cosmetic thread of the clicked face's own feature -------------------------------------

        // How sure we are that a cosmetic thread is the CLICKED face's, best first.
        private const int RankOnFace = 0;     // its edge touches this face
        private const int RankCoaxial = 1;    // its edge is coaxial with this face
        private const int RankOtherHole = 2;  // its edge was read, and it is somewhere else
        private const int RankUnknown = 3;    // its edge could not be read: no evidence either way

        // A matriz / simetría copy is exactly as wide as the hole it copies (metres, 0.01 mm).
        private const double SameDiameter = 1e-5;

        /// <summary>A cosmetic thread found under the clicked face's feature, with how sure we are.</summary>
        private sealed class ScopedThread
        {
            public ThreadMatch Match;
            public int Rank;
        }

        /// <summary>
        /// The cosmetic thread of the face the user clicked, read from that face's OWN feature instead
        /// of by scanning the part for a thread of a similar diameter. This is the case of a thread
        /// added by hand to a plain cut: SolidWorks nests it under the cut, so
        /// <see cref="IFeature.GetFirstSubFeature"/> from the face's owner finds it.
        ///
        /// One cut can bore SEVERAL holes and carry one thread per hole, so every thread is collected
        /// and tied back to the clicked face through <see cref="ICosmeticThreadFeatureData.Edge"/> (see
        /// <see cref="RankThreadEdge"/>) — the whole point being that the thread of the hole NEXT TO
        /// the clicked one is not reported on it.
        ///
        /// <paramref name="plain"/> comes back true when every thread of the feature was located and
        /// none of them is on this face: the hole is then unthreaded as a matter of fact, and the caller
        /// must NOT fall back to the part-wide diameter scan — that scan has no idea which hole is which
        /// and would hand back the sibling's thread again.
        ///
        /// <paramref name="patterned"/>: on a COPY (matriz / simetría) the threads hang from the original
        /// operation and their edges sit on the ORIGINAL holes, so testing them against the clicked face
        /// would reject every one as "somebody else's". They are tested instead against the original's
        /// faces of the clicked diameter — a copy is exactly as wide as the hole it copies — so a plain
        /// Ø3 copy is told apart from an M3 one even when the same cut drilled both.
        ///
        /// <paramref name="external"/>: the clicked face is the outside of a shaft (true), a hole wall
        /// (false) or unknown (null). A coaxial thread of the other kind belongs to the other side of
        /// the wall — the tapped bore of a hollow shaft, say — and is not this face's.
        /// </summary>
        private ThreadMatch FindThreadOnFace(IFeature feat, IFace2 face, double bore, bool patterned,
                                             bool? external, out bool plain)
        {
            plain = false;
            if (feat == null || face == null) return null;

            var found = new List<ScopedThread>();
            if (patterned)
            {
                var originals = OriginalFaces(feat, bore);
                try { CollectScopedThreads(found, feat, d => RankOnOriginals(d, originals), 0); }
                finally { ComRelease.ReleaseAll(originals); }
            }
            else
            {
                double[] axis = HoleAxis(face);
                CollectScopedThreads(found, feat, d => RankThreadEdge(d, face, axis), 0);
            }
            if (found.Count == 0) return null;

            LogScopedThreads(feat, found);

            // Best evidence wins; between equally-evidenced threads the nearest nominal diameter does.
            ScopedThread best = null;
            foreach (var t in found)
            {
                if (t.Rank > RankCoaxial) continue;
                if (t.Rank == RankCoaxial && external.HasValue && external.Value != t.Match.External) continue;
                if (best == null || t.Rank < best.Rank
                    || (t.Rank == best.Rank && DiaCost(t, bore) < DiaCost(best, bore)))
                {
                    best = t;
                }
            }
            if (best != null) return best.Match;

            // Nothing is on this face. Every thread accounted for -> the hole is plain, full stop.
            bool blind = false;
            foreach (var t in found)
            {
                if (t.Rank == RankUnknown) { blind = true; break; }
            }
            if (!blind)
            {
                plain = true;
                return null;
            }

            // Some edge could not be read, so absence of a match proves nothing: fall back to the
            // diameter, with the same tolerance the part-wide scan uses, but still restricted to the
            // threads of THIS feature. Anything wider than nominal is clearance, not a thread (checked
            // by the caller, on the winner).
            foreach (var t in found)
            {
                if (t.Rank != RankUnknown || t.Match.NominalDia <= 0 || bore <= 0) continue;
                if (!IsThreadCandidate(t.Match, bore, external)) continue;
                if (best == null || DiaCost(t, bore) < DiaCost(best, bore)) best = t;
            }
            return best != null ? best.Match : null;
        }

        /// <summary>
        /// Cylindrical faces of the original operation <paramref name="feat"/> as wide as the clicked
        /// copy. Returned for the caller to release; the rest are released here.
        /// </summary>
        private static List<IFace2> OriginalFaces(IFeature feat, double bore)
        {
            var hits = new List<IFace2>();
            var faces = Try(() => feat.GetFaces()) as object[];
            if (faces == null || bore <= 0) { ComRelease.ReleaseAll(faces ?? new object[0]); return hits; }

            foreach (var o in faces)
            {
                var f = o as IFace2;
                if (f != null && Math.Abs(CylinderDiameter(f) - bore) <= SameDiameter) hits.Add(f);
                else ComRelease.Release(o);
            }
            return hits;
        }

        /// <summary>
        /// Best evidence that a thread belongs to ANY of the original holes the copy can stand for.
        /// No original of that diameter = no evidence.
        /// </summary>
        private static int RankOnOriginals(ICosmeticThreadFeatureData data, List<IFace2> originals)
        {
            int best = RankUnknown;
            foreach (var f in originals)
            {
                best = Math.Min(best, RankThreadEdge(data, f, HoleAxis(f)));
            }
            return best;
        }

        /// <summary>
        /// Writes what the scoped search had to work with, once per feature: which threads hang under it
        /// and — the part that decides everything — whether their edge could be read at all. An
        /// unreadable edge is the one case where the search cannot tell a plain hole from a threaded one.
        /// </summary>
        private void LogScopedThreads(IFeature feat, List<ScopedThread> found)
        {
            string name = Safe(() => feat.Name);
            if (string.IsNullOrEmpty(name) || !_threadLogged.Add(name)) return;

            var parts = new List<string>();
            foreach (var t in found)
            {
                parts.Add((ThreadName(t.Match) ?? "?") + " Ø" + Mm(t.Match.NominalDia) +
                          (t.Match.External ? " exterior" : "") +
                          (t.Rank == RankUnknown ? " (arista ilegible)" : " (arista legible)"));
            }
            _log.Log("IdentificarRosca", "Assembly", LogOutcome.Success,
                "Roscas cosméticas bajo " + name + ": " + found.Count, string.Join(" | ", parts));
        }

        private static double DiaCost(ScopedThread t, double bore)
        {
            return ThreadCost(t.Match, bore);
        }

        /// <summary>
        /// Every cosmetic thread under <paramref name="feat"/>, ranked by <paramref name="rank"/>. The
        /// sub-tree is walked (the thread can hang one or two levels down) and each sub-feature is
        /// probed by CAST rather than by <c>GetTypeName2</c>: the name is not reliable, and the cast
        /// costs the same. Mirrors <see cref="CollectThreadsInto"/>, including its release order.
        /// </summary>
        private static void CollectScopedThreads(List<ScopedThread> into, IFeature feat,
                                                 Func<ICosmeticThreadFeatureData, int> rank, int depth)
        {
            if (feat == null || depth > 4) return;

            var sub = Try(() => feat.GetFirstSubFeature()) as IFeature;
            while (sub != null)
            {
                var cur = sub;

                object def = Try(() => cur.GetDefinition());
                var data = def as ICosmeticThreadFeatureData;
                if (data != null)
                {
                    double nominal = SafeD(() => data.Diameter);
                    if (nominal > 0)
                    {
                        into.Add(new ScopedThread
                        {
                            Rank = rank(data),
                            Match = ToMatch(data, nominal)
                        });
                    }
                }
                else
                {
                    CollectScopedThreads(into, cur, rank, depth + 1);
                }

                sub = Try(() => cur.GetNextSubFeature()) as IFeature;
                ComRelease.Release(def);
                ComRelease.Release(cur);
            }
        }

        /// <summary>
        /// How strongly a cosmetic thread belongs to the clicked face, from the edge it was applied to.
        ///
        /// The edge's two adjacent faces are the direct answer, but they only work when the thread sits
        /// on the mouth of the bore itself: chamfer a tapped hole and the thread's edge is shared by the
        /// top face and the CHAMFER, not by the bore, so the clicked cylinder is not adjacent to it.
        /// A non-match therefore never rejects the thread — it falls back to comparing the edge's own
        /// axis with the face's, which survives chamfers and still tells two holes of the same cut
        /// apart.
        ///
        /// <see cref="ICosmeticThreadFeatureData.Edge"/> may also come back null, because feature-data
        /// properties that return entities normally need <c>AccessSelections</c> first — which rolls the
        /// model back and drops the selection, so it is NEVER called here (see
        /// <see cref="ScheduleAdvancedRead"/> for what that costs). Unreadable edge = no evidence.
        /// </summary>
        private static int RankThreadEdge(ICosmeticThreadFeatureData data, IFace2 face, double[] axis)
        {
            using (var com = new ComScope())
            {
                var edge = com.Track(Try(() => data.Edge) as IEdge);
                if (edge == null) return RankUnknown;

                // Both faces are released even when one of them IS the clicked face: the array carries
                // its own reference count, separate from the caller's.
                var faces = com.TrackAll(Try(() => edge.GetTwoAdjacentFaces2()) as object[]);
                if (faces != null)
                {
                    foreach (var o in faces)
                    {
                        var f = o as IFace2;
                        if (f != null && SameFace(face, f)) return RankOnFace;
                    }
                }

                return AxisVerdict(edge, axis);
            }
        }

        /// <summary>
        /// Whether the thread's edge runs along the clicked face's own axis — the same test
        /// <see cref="CoaxialFaces"/> applies to faces. A NEGATIVE answer is what tells one hole of a
        /// multi-hole cut from another, so it is only given when the comparison could really be made:
        /// no axis, no circular edge and no usable parameters all report
        /// <see cref="RankUnknown"/> instead of pretending the thread is somebody else's.
        /// </summary>
        private static int AxisVerdict(IEdge edge, double[] axis)
        {
            if (axis == null) return RankUnknown;

            using (var com = new ComScope())
            {
                var curve = com.Track(Try(() => edge.GetCurve()) as ICurve);
                if (curve == null || !curve.IsCircle()) return RankUnknown;

                var cp = curve.CircleParams as double[]; // [cx,cy,cz, ax,ay,az, radius]
                if (cp == null || cp.Length < 6) return RankUnknown;

                double len = Math.Sqrt(cp[3] * cp[3] + cp[4] * cp[4] + cp[5] * cp[5]);
                if (len < 1e-12) return RankUnknown;

                var other = new[] { cp[0], cp[1], cp[2], cp[3] / len, cp[4] / len, cp[5] / len };
                bool coaxial = Math.Abs(other[3] * axis[3] + other[4] * axis[4] + other[5] * axis[5]) >= 0.999
                    && AxisOffset(other, axis) <= 1e-5;
                return coaxial ? RankCoaxial : RankOtherHole;
            }
        }

        /// <summary>
        /// Same face? <see cref="IFace2.IsSame"/> is the API's own answer, but it is asked SECOND: the
        /// pointer comparison already used across this file is free and cannot throw.
        /// </summary>
        private static bool SameFace(IFace2 a, IFace2 b)
        {
            if (a == null || b == null) return false;
            if (SameCom(a, b)) return true;
            try { return a.IsSame(b); } catch { return false; }
        }

        // ---- sibling cosmetic-thread lookup by diameter --------------------------------------------

        private sealed class ThreadMatch
        {
            public string Callout;
            public string Size;
            public double NominalDia; // metres
            public double Depth;      // metres, 0 when through / unknown
            public bool Through;
            // Thread on the OUTSIDE of a shaft: SolidWorks then stores the MINOR diameter in
            // NominalDia (DiameterType = swCosmeticThread_MinorDiameter), not the nominal one.
            public bool External;
            // A straight thread INSIDE a hole (DiameterType = swCosmeticThread_MajorDiameter): neither a
            // shaft's thread nor a tapered one.
            public bool StraightInternal;
        }

        /// <summary>
        /// Scans the component's part for cosmetic-thread features and returns the one whose nominal
        /// diameter best matches the measured bore (nominal is >= the modelled tap-drill bore). Used
        /// to recover the thread callout when the thread is a standalone feature on a plain cut. Threads
        /// whose edge is known to sit on another hole are skipped (see <see cref="ThreadOf"/>). Never
        /// used on a matriz / simetría copy.
        ///
        /// On the OUTSIDE of a shaft the thread also hangs under ordinary features — the revolution, or
        /// the línea de partición that rings the threaded stretch — which may not be the clicked face's
        /// own feature, so there every feature's sub-features are looked at too. Only there: a hole keeps
        /// the old, narrower scan, which is what stops a plain Ø3 reading as an M3 cut elsewhere.
        /// </summary>
        private ThreadMatch FindCosmeticThreadByDiameter(Component2 comp, IFace2 face, double boreDia, bool? external)
        {
            var part = comp != null ? comp.GetModelDoc2() as IModelDoc2 : null;
            if (part == null)
            {
                return null;
            }

            ThreadMatch best = null;
            double bestDiff = double.MaxValue;
            double[] axis = HoleAxis(face);
            Action<ThreadMatch> consider = m =>
            {
                if (m == null || m.NominalDia <= 0) return;
                double diff = ThreadCost(m, boreDia);
                if (diff < bestDiff) { bestDiff = diff; best = m; }
            };

            try
            {
                // Every feature walked is a reference of its own: released as soon as we step past it,
                // otherwise a click on a hole in a big part strands the entire tree.
                var f = part.FirstFeature() as IFeature;
                while (f != null)
                {
                    var cur = f;
                    string type = null;
                    try { type = cur.GetTypeName2(); } catch { }

                    // Standalone cosmetic thread, or one buried inside a hole feature (a hole wizard and
                    // an advanced hole both keep the thread of their tapped element as a sub-feature).
                    if (!string.IsNullOrEmpty(type) && type.IndexOf("Thread", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        consider(ThreadOf(cur, boreDia, face, axis, external));
                    }
                    else if (!string.IsNullOrEmpty(type) && type.IndexOf("Hole", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        consider(FindThreadInFeature(cur, boreDia, face, axis, external));
                    }
                    else if (external == true)
                    {
                        ConsiderSubThreads(cur, boreDia, face, axis, external, consider);
                    }

                    f = cur.GetNextFeature() as IFeature;
                    ComRelease.Release(cur);
                }
            }
            finally { ComRelease.Release(part); }

            return best;
        }

        /// <summary>
        /// Cosmetic threads hanging directly under an ordinary feature. Filtered by TYPE NAME before
        /// anything else is read — this runs over the whole tree, and most sub-features are sketches —
        /// so only "CosmeticThread" sub-features pay for a <c>GetDefinition</c>.
        /// </summary>
        private static void ConsiderSubThreads(IFeature feat, double boreDia, IFace2 face, double[] axis,
                                               bool? external, Action<ThreadMatch> consider)
        {
            var sub = Try(() => feat.GetFirstSubFeature()) as IFeature;
            while (sub != null)
            {
                var cur = sub;
                string type = Safe(() => cur.GetTypeName2());
                if (!string.IsNullOrEmpty(type) && type.IndexOf("Thread", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    consider(ThreadOf(cur, boreDia, face, axis, external));
                }
                sub = Try(() => cur.GetNextSubFeature()) as IFeature;
                ComRelease.Release(cur);
            }
        }

        // ---- matrices y simetrías --------------------------------------------------------------------

        /// <summary>
        /// Whether the owning feature is a matriz — every repetition SolidWorks knows carries "Pattern"
        /// in its type name ("LPattern", "CirPattern", "CurvePattern", "TablePattern", "FillPattern",
        /// "Derived...") — or a simetría ("MirrorPattern" for a mirrored operation, "MirrorSolid" for a
        /// mirrored body). A face owned by one of these is a COPY: the hole itself is defined elsewhere.
        ///
        /// Sheet metal's "FlatPattern" is the one type that carries the word without repeating anything,
        /// so it is excluded: its faces are the unfolded body's own.
        /// </summary>
        private static bool IsPatternType(string type)
        {
            if (string.IsNullOrEmpty(type)) return false;
            if (type.IndexOf("FlatPattern", StringComparison.OrdinalIgnoreCase) >= 0) return false;
            return type.IndexOf("Pattern", StringComparison.OrdinalIgnoreCase) >= 0
                || type.IndexOf("Mirror", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>
        /// The operation a matriz / simetría repeats, read from its PARENTS: SolidWorks lists the repeated
        /// operations — together with the plane, axis or edges that place the copies — as parents of the
        /// pattern. They do NOT hang under it as sub-features (looking there always came back empty).
        /// No <c>AccessSelections</c>, so the model is never rolled back and the live callout survives.
        ///
        /// A copy is exactly as wide as its original, so the parent with a face of the clicked diameter
        /// is the one: a plain cut as much as a hole wizard, so a plain Ø3 copy resolves to its plain cut
        /// and never to an M3 tap repeated by the same simetría. A matriz of a matriz is walked through.
        /// The returned reference belongs to the CALLER; null when no parent has a face of that diameter
        /// (a mirrored body, typically).
        /// </summary>
        private IFeature SeedHoleFeature(IFeature pattern, IFace2 face)
        {
            var seeds = new List<IFeature>();
            CollectSeedCandidates(seeds, pattern, 0);

            IFeature best = null;
            double bestCost = double.MaxValue;
            double dia = FaceDiameter(face);
            foreach (var f in seeds)
            {
                double cost = SeedCost(f, dia);
                if (cost > SameDiameter || cost >= bestCost) continue;
                bestCost = cost;
                best = f;
            }

            // Only the winner outlives this call — once: a parent reached twice was acquired twice.
            bool kept = false;
            foreach (var f in seeds)
            {
                if (!kept && ReferenceEquals(f, best)) { kept = true; continue; }
                ComRelease.Release(f);
            }

            LogSeed(pattern, best, seeds.Count);
            return best;
        }

        /// <summary>
        /// Every parent of <paramref name="feat"/> that owns faces. A parent that is itself a matriz is
        /// not a candidate — its faces are copies too — but its own parents are. Planes, axes and
        /// sketches own no faces and are dropped. Kept features are handed to the caller.
        /// </summary>
        private static void CollectSeedCandidates(List<IFeature> into, IFeature feat, int depth)
        {
            if (feat == null || depth > 4) return;

            var parents = Try(() => feat.GetParents()) as object[];
            if (parents == null) return;

            foreach (var o in parents)
            {
                var p = o as IFeature;
                if (p == null) { ComRelease.Release(o); continue; }

                if (IsPatternType(Safe(() => p.GetTypeName2())))
                {
                    CollectSeedCandidates(into, p, depth + 1);
                    ComRelease.Release(p);
                }
                else if (SafeI(() => p.GetFaceCount()) > 0)
                {
                    into.Add(p);
                }
                else
                {
                    ComRelease.Release(p);
                }
            }
        }

        /// <summary>
        /// How far a candidate's own geometry is from the clicked instance's: the smallest difference
        /// between the diameter of any cylindrical / conical face the operation cut and
        /// <paramref name="dia"/>. Measured instead of read, so it works the same for a wizard, an
        /// advanced hole or a plain cut. Candidates with no geometry to compare score a constant far
        /// above <see cref="SameDiameter"/>, so they are never taken.
        /// </summary>
        private static double SeedCost(IFeature seed, double dia)
        {
            if (dia <= 0) return 0.001;

            double best = double.MaxValue;
            using (var com = new ComScope())
            {
                var faces = com.TrackAll(Try(() => seed.GetFaces()) as object[]);
                if (faces != null)
                {
                    foreach (var o in faces)
                    {
                        double d = FaceDiameter(o as IFace2);
                        if (d <= 0) continue;
                        double cost = Math.Abs(d - dia);
                        if (cost < best) best = cost;
                    }
                }
            }
            return best == double.MaxValue ? 0.001 : best;
        }

        /// <summary>Diameter of a cylindrical face, widest diameter of a conical one, or 0.</summary>
        private static double FaceDiameter(IFace2 f)
        {
            double dia = CylinderDiameter(f);
            if (dia > 0) return dia;

            double dMin, dMax;
            return ConeDiameters(f, out dMin, out dMax) ? dMax : 0;
        }

        /// <summary>Which operation a matriz was read through, once per matriz.</summary>
        private void LogSeed(IFeature pattern, IFeature seed, int candidates)
        {
            string name = Safe(() => pattern.Name);
            if (string.IsNullOrEmpty(name) || !_seedLogged.Add(name)) return;

            _log.Log("IdentificarRosca", "Assembly",
                seed != null ? LogOutcome.Success : LogOutcome.Cancel,
                seed != null
                    ? "Matriz " + name + ": datos leídos de " + (Safe(() => seed.Name) ?? "?")
                    : "Matriz " + name + ": sin operación de origen legible",
                candidates + " candidata(s)");
        }

        /// <summary>True when the component is loaded lightweight (feature/thread data unavailable).</summary>
        private static bool IsComponentLightweight(Component2 comp)
        {
            if (comp == null) return false;
            try
            {
                int s = comp.GetSuppression2();
                return s == (int)swComponentSuppressionState_e.swComponentLightweight
                    || s == (int)swComponentSuppressionState_e.swComponentFullyLightweight;
            }
            catch { return false; }
        }

        // ---- geometry ------------------------------------------------------------------------------

        private static bool IsCylindrical(IFace2 face)
        {
            if (face == null) return false;
            var surf = face.GetSurface() as ISurface;
            try { return surf != null && surf.IsCylinder(); }
            finally { ComRelease.Release(surf); }
        }

        private static bool IsConical(IFace2 face)
        {
            if (face == null) return false;
            var surf = face.GetSurface() as ISurface;
            try { return surf != null && surf.IsCone(); }
            finally { ComRelease.Release(surf); }
        }

        private static bool IsCircular(IEdge edge)
        {
            if (edge == null) return false;
            var curve = edge.GetCurve() as ICurve;
            try { return curve != null && curve.IsCircle(); }
            finally { ComRelease.Release(curve); }
        }

        /// <summary>Diameter (metres) of a circular edge, or 0.</summary>
        private static double CircleDiameter(IEdge edge)
        {
            var curve = edge != null ? Try(() => edge.GetCurve()) as ICurve : null;
            try
            {
                if (curve == null || !curve.IsCircle()) return 0;
                var p = curve.CircleParams as double[]; // [cx,cy,cz, ax,ay,az, radius]
                return p != null && p.Length >= 7 ? p[6] * 2.0 : 0;
            }
            finally { ComRelease.Release(curve); }
        }

        /// <summary>Diameter (metres) of a cylindrical face, or 0 when the face is not a cylinder.</summary>
        private static double CylinderDiameter(IFace2 face)
        {
            if (face == null) return 0;
            var surf = face.GetSurface() as ISurface;
            try
            {
                if (surf == null || !surf.IsCylinder()) return 0;
                var p = surf.CylinderParams as double[]; // [ox,oy,oz, ax,ay,az, radius]
                if (p == null || p.Length < 7) return 0;
                return p[6] * 2.0;
            }
            finally { ComRelease.Release(surf); }
        }

        /// <summary>
        /// Smallest / largest diameter (metres) of a conical face, taken from its own circular edges
        /// (the exact cut extremes). Falls back to the cone's own radius when the face has no circular
        /// edge. Returns false when the face is not a cone.
        /// </summary>
        private static bool ConeDiameters(IFace2 face, out double dMin, out double dMax)
        {
            dMin = dMax = 0;
            if (!IsConical(face)) return false;

            double min = double.MaxValue, max = 0;
            using (var com = new ComScope())
            {
                var edges = com.TrackAll(face.GetEdges() as object[]);
                if (edges != null)
                {
                    foreach (var o in edges)
                    {
                        var e = o as IEdge;
                        if (e == null) continue;
                        var curve = com.Track(e.GetCurve() as ICurve);
                        if (curve == null || !curve.IsCircle()) continue;
                        var cp = curve.CircleParams as double[]; // [cx,cy,cz, ax,ay,az, radius]
                        if (cp == null || cp.Length < 7) continue;
                        double dia = cp[6] * 2.0;
                        if (dia <= 0) continue;
                        if (dia < min) min = dia;
                        if (dia > max) max = dia;
                    }
                }

                if (max <= 0)
                {
                    var surf = com.Track(face.GetSurface() as ISurface);
                    var p = surf != null ? surf.ConeParams as double[] : null; // [ox,oy,oz, ax,ay,az, radius, halfAngle]
                    if (p == null || p.Length < 7 || p[6] <= 0) return false;
                    min = max = p[6] * 2.0;
                }
            }

            dMin = min == double.MaxValue ? max : min;
            dMax = max;
            return true;
        }

        /// <summary>
        /// Axis of a cylindrical / conical face as {ox,oy,oz, dx,dy,dz} with a unit direction, or null.
        /// Coordinates are the ones the face reports (part space), which is all the axial comparisons
        /// below need since they only ever mix faces of the same body.
        /// </summary>
        private static double[] HoleAxis(IFace2 face)
        {
            var surf = face != null ? face.GetSurface() as ISurface : null;
            if (surf == null) return null;
            try
            {
                double[] p = null;
                if (surf.IsCylinder()) p = surf.CylinderParams as double[];   // [ox,oy,oz, ax,ay,az, r]
                else if (surf.IsCone()) p = surf.ConeParams as double[];      // [ox,oy,oz, ax,ay,az, r, halfAngle]
                if (p == null || p.Length < 6) return null;

                double len = Math.Sqrt(p[3] * p[3] + p[4] * p[4] + p[5] * p[5]);
                if (len < 1e-12) return null;
                return new[] { p[0], p[1], p[2], p[3] / len, p[4] / len, p[5] / len };
            }
            finally { ComRelease.Release(surf); }
        }

        /// <summary>Position of the face's bounding-box centre along <paramref name="axis"/> (metres).</summary>
        private static double AxialCoord(IFace2 face, double[] axis)
        {
            var box = face != null ? face.GetBox() as double[] : null; // [x1,y1,z1, x2,y2,z2]
            if (box == null || box.Length < 6) return 0;
            double vx = (box[0] + box[3]) / 2 - axis[0];
            double vy = (box[1] + box[4]) / 2 - axis[1];
            double vz = (box[2] + box[5]) / 2 - axis[2];
            return vx * axis[3] + vy * axis[4] + vz * axis[5];
        }

        /// <summary>
        /// Axial span of a face, from the points of its edges projected on the hole axis: this is the
        /// LENGTH of that stretch of the hole. A circular edge (the end of a bore) is represented by its
        /// centre, which sits exactly at that end's axial position. False when the face has no edge.
        /// </summary>
        private static bool FaceAxialExtent(IFace2 face, double[] axis, out double tMin, out double tMax)
        {
            tMin = double.MaxValue;
            tMax = double.MinValue;

            using (var com = new ComScope())
            {
                var edges = com.TrackAll(face != null ? face.GetEdges() as object[] : null);
                if (edges == null) return false;

                foreach (var o in edges)
                {
                    var e = o as IEdge;
                    if (e == null) continue;

                    var curve = com.Track(Try(() => e.GetCurve()) as ICurve);
                    if (curve != null && curve.IsCircle())
                    {
                        Span(curve.CircleParams as double[], axis, ref tMin, ref tMax); // [cx,cy,cz, ...]
                        continue;
                    }

                    Span(VertexPoint(com.Track(Try(() => e.GetStartVertex()))), axis, ref tMin, ref tMax);
                    Span(VertexPoint(com.Track(Try(() => e.GetEndVertex()))), axis, ref tMin, ref tMax);

                    // Any other curve: where a hole comes out on a curved face (the side of a shaft, a
                    // fillet) its end is a CLOSED intersection curve — no vertices at all — and even an
                    // open one can reach furthest along the axis between its ends. Sampled.
                    if (curve == null || !curve.IsLine()) SpanSampled(com, e, axis, ref tMin, ref tMax);
                }
            }
            return tMax >= tMin;
        }

        /// <summary>Widens [tMin, tMax] with points sampled along the edge.</summary>
        private static void SpanSampled(ComScope com, IEdge e, double[] axis, ref double tMin, ref double tMax)
        {
            var cp = com.Track(Try(() => e.GetCurveParams3()) as ICurveParamData);
            if (cp == null) return;
            double u0, u1;
            try { u0 = cp.UMinValue; u1 = cp.UMaxValue; } catch { return; }
            if (!(u1 > u0)) return;

            const int Samples = 24;
            for (int i = 0; i <= Samples; i++)
            {
                double u = u0 + (u1 - u0) * i / Samples;
                Span(Try(() => e.Evaluate2(u, 0)) as double[], axis, ref tMin, ref tMax); // [x,y,z, ...]
            }
        }

        private static void Span(double[] pt, double[] axis, ref double tMin, ref double tMax)
        {
            if (pt == null || pt.Length < 3) return;
            double t = (pt[0] - axis[0]) * axis[3] + (pt[1] - axis[1]) * axis[4] + (pt[2] - axis[2]) * axis[5];
            if (t < tMin) tMin = t;
            if (t > tMax) tMax = t;
        }

        private static double[] VertexPoint(object vertex)
        {
            var v = vertex as IVertex;
            return v != null ? v.GetPoint() as double[] : null;
        }

        /// <summary>
        /// Every cylindrical / conical face of the same body sharing <paramref name="axis"/> — i.e. the
        /// faces cut by the same coaxial hole, used to measure how deep the clicked face sits.
        ///
        /// Returns a LIST the caller must release (see <see cref="MeasureHoleStack"/>); the body and the
        /// faces that did not match are released here. Walking a whole body means one reference per face,
        /// so on a part with thousands of faces this is where pick-mode used to bleed on every click.
        /// Releasing an element is always balanced: the array carries its own reference count, even for
        /// the clicked face the caller already holds.
        /// </summary>
        private static List<IFace2> CoaxialFaces(IFace2 face, double[] axis)
        {
            var hits = new List<IFace2>();

            var body = face != null ? face.GetBody() as IBody2 : null;
            if (body == null) return hits;

            try
            {
                var faces = body.GetFaces() as object[];
                if (faces == null) return hits;

                foreach (var o in faces)
                {
                    var f = o as IFace2;
                    if (f == null) { ComRelease.Release(o); continue; }

                    double[] fa = HoleAxis(f);
                    if (fa != null && OnAxis(fa, axis)) hits.Add(f);
                    else ComRelease.Release(f);
                }
                return hits;
            }
            finally { ComRelease.Release(body); }
        }

        /// <summary>Same axis line: parallel, and on the same line rather than merely parallel to it.</summary>
        private static bool OnAxis(double[] other, double[] axis)
        {
            return Math.Abs(other[3] * axis[3] + other[4] * axis[4] + other[5] * axis[5]) >= 0.999
                && AxisOffset(other, axis) <= 1e-5;
        }

        /// <summary>Perpendicular distance from another axis' origin to the reference axis line.</summary>
        private static double AxisOffset(double[] other, double[] axis)
        {
            double vx = other[0] - axis[0], vy = other[1] - axis[1], vz = other[2] - axis[2];
            double d = vx * axis[3] + vy * axis[4] + vz * axis[5];
            double px = vx - d * axis[3], py = vy - d * axis[4], pz = vz - d * axis[5];
            return Math.Sqrt(px * px + py * py + pz * pz);
        }

        // ---- callout -------------------------------------------------------------------------------

        /// <summary>
        /// Builds the callout as an INDEPENDENT one (<see cref="IModelDocExtension.CreateCallout"/>):
        /// its leader points at <paramref name="pick"/>, the point the user clicked, and the box goes
        /// where the user last dragged one (see <see cref="CalloutAnchor"/>). A callout hung on the
        /// selection (<see cref="ISelectionMgr.SetCallout"/>) cannot be placed — SolidWorks puts it
        /// itself and ignores <see cref="ICallout.Position"/>, which only applies to independent ones.
        /// Being independent, it does not vanish on its own when the entity is deselected:
        /// <see cref="ScheduleCalloutCheck"/> hides it. The handler must be COM-visible for
        /// SolidWorks to accept it.
        /// </summary>
        private void ShowCallout(double[] pick, IEntity entity, HoleDescription desc)
        {
            // Replace any previous callout so only the latest hole is annotated.
            HideCurrentCallout();

            var lines = desc.Lines;
            bool stored = false;
            try
            {
                if (pick == null || pick.Length < 3)
                {
                    _log.Log("IdentificarRosca", "Assembly", LogOutcome.Error, "No selection point for the callout");
                    return;
                }

                ICallout callout;
                var handler = new HoleCalloutHandler();
                using (var com = new ComScope())
                {
                    var ext = com.Track(_pickModel?.Extension as IModelDocExtension);
                    callout = ext != null ? ext.CreateCallout(lines.Count, handler) as ICallout : null;
                }
                if (callout == null)
                {
                    _log.Log("IdentificarRosca", "Assembly", LogOutcome.Error, "CreateCallout returned null");
                    return;
                }

                callout.SkipColon = false;
                for (int i = 0; i < lines.Count; i++)
                {
                    var parts = lines[i].Split(new[] { '|' }, 2);
                    string label = parts[0];
                    string value = parts.Length > 1 ? parts[1] : string.Empty;

                    callout.set_Label2(i, label);
                    callout.set_Value(i, value);
                    callout.set_ValueInactive(i, true); // every value is read-only informational
                    callout.SetTargetPoint(i, pick[0], pick[1], pick[2]);
                }
                try { callout.SetLeader(true, false); } catch { }

                // Display FIRST, then Position, then a redraw: a position given to a callout that is not
                // on screen yet is dropped, and Position then reads back null when it is hidden.
                bool ok = callout.Display(true);
                var at = _savedCalloutPos ?? CalloutAnchor(pick) ?? new[] { pick[0], pick[1], pick[2] };
                SetCalloutPosition(callout, at);
                _calloutSetAt = at;
                _calloutAnchor = at;
                _calloutSerial++;

                _currentCallout = callout;
                _currentCalloutHandler = handler;
                _calloutEntity = entity;
                _calloutLines = new List<string>(lines);
                stored = true;

                try { _pickModel?.GraphicsRedraw2(); } catch { }

                if (!ok)
                {
                    _log.Log("IdentificarRosca", "Assembly", LogOutcome.Error, "Callout.Display(true) returned false");
                }
            }
            catch (Exception ex)
            {
                _log.Log("IdentificarRosca", "Assembly", LogOutcome.Error, "CreateCallout failed", ex.ToString());
            }
            finally
            {
                // The caller handed the entity over; if it did not end up in _calloutEntity nobody
                // else will ever release it.
                if (!stored) ComRelease.Release(entity);
            }
        }

        /// <summary>
        /// Resolves a lightweight component so its feature data (threads) becomes readable, then
        /// annotates the same face again. Deferred via a one-shot timer because we run inside
        /// NewSelectionNotify: resolving reloads the component and invalidates the selected face, so
        /// doing it mid-notification would re-enter SolidWorks and crash.
        ///
        /// <paramref name="face"/> is the face the user clicked; its position is captured BEFORE the
        /// reload so the face can be re-selected afterwards if SolidWorks drops the selection.
        /// </summary>
        private void ScheduleResolve(Component2 comp, IFace2 face)
        {
            // Ownership of comp was handed over by the caller: every path from here must give it back.
            if (comp == null) return;
            if (_resolvePending) { ComRelease.Release(comp); return; }

            // One attempt per component: if resolving fails (missing file, read-only assembly...) the
            // component stays lightweight and retrying on every click would loop forever.
            string key = Safe(() => comp.Name2);
            if (!string.IsNullOrEmpty(key) && !_resolveAttempted.Add(key))
            {
                ComRelease.Release(comp);
                return;
            }

            double[] pt = FacePoint(face);
            _resolvePending = true;

            var timer = new System.Windows.Forms.Timer { Interval = 1 };
            timer.Tick += (s, e) =>
            {
                timer.Stop();
                timer.Dispose();
                try
                {
                    comp.SetSuppression2((int)swComponentSuppressionState_e.swComponentFullyResolved);
                    if (!ReselectFace(comp, pt))
                    {
                        // Selection survived the reload -> describe it as usual.
                        RefreshCalloutFromSelection();
                    }
                    // When ReselectFace re-selected the face, its NewSelectionNotify does the rest.
                }
                catch (Exception ex)
                {
                    _log.Log("IdentificarRosca", "Assembly", LogOutcome.Error, "Resolver aligerado falló", ex.ToString());
                }
                finally
                {
                    _resolvePending = false;
                    ComRelease.Release(comp);
                }
            };
            timer.Start();
        }

        /// <summary>A point lying on the face (part space), used to find it again after a reload.</summary>
        private static double[] FacePoint(IFace2 face)
        {
            if (face == null) return null;
            try
            {
                var box = face.GetBox() as double[]; // [x1,y1,z1, x2,y2,z2]
                if (box == null || box.Length < 6) return null;
                var p = face.GetClosestPointOn((box[0] + box[3]) / 2, (box[1] + box[4]) / 2, (box[2] + box[5]) / 2) as double[];
                return p != null && p.Length >= 3 ? new[] { p[0], p[1], p[2] } : null;
            }
            catch { return null; }
        }

        /// <summary>
        /// Re-selects the face at <paramref name="pt"/> on a just-resolved component. Returns true when
        /// it selected something (the selection notification then rebuilds the callout), false when the
        /// caller should simply re-read the current selection.
        /// </summary>
        private bool ReselectFace(Component2 comp, double[] pt)
        {
            if (pt == null || _pickModel == null) return false;

            using (var com = new ComScope())
            {
                var selMgr = com.Track(_pickModel.SelectionManager as ISelectionMgr);
                if (selMgr == null) return false;

                // Selection survived the reload: nothing to do.
                if (selMgr.GetSelectedObjectCount2(-1) > 0) return false;

                var body = com.Track(comp.GetBody() as IBody2);
                if (body == null) return false;

                var faces = com.TrackAll(body.GetFaces() as object[]);
                if (faces == null) return false;

                const double tol = 1e-6; // 0.001 mm
                foreach (var o in faces)
                {
                    var f = o as IFace2;
                    if (f == null || !(IsCylindrical(f) || IsConical(f))) continue;

                    double[] q = null;
                    try { q = f.GetClosestPointOn(pt[0], pt[1], pt[2]) as double[]; } catch { }
                    if (q == null || q.Length < 3) continue;
                    double dx = q[0] - pt[0], dy = q[1] - pt[1], dz = q[2] - pt[2];
                    if (dx * dx + dy * dy + dz * dz > tol * tol) continue;

                    var ent = f as IEntity;
                    // Selecting fires NewSelectionNotify, which acquires its own reference to the face;
                    // this one still belongs to the scope.
                    if (ent != null && ent.Select4(false, null)) return true;
                }
                return false;
            }
        }

        private void HideCurrentCallout()
        {
            if (_currentCallout == null) return;
            SaveCalloutPosition();
            try { _currentCallout.Display(false); } catch { }

            // Both were handed over by ShowCallout and are ours to give back.
            ComRelease.Release(_currentCallout);
            ComRelease.Release(_calloutEntity);

            _currentCallout = null;
            _currentCalloutHandler = null;
            _calloutEntity = null;
            _calloutLines = null;
            _calloutSetAt = null;
            _calloutAnchor = null;
            _mouseDownPx = null;
            try { _pickModel?.GraphicsRedraw2(); } catch { }
        }

        // ---- callout position ----------------------------------------------------------------------

        // Where the first callout opens: up and to the right of the click (pixels).
        private const double DefaultCalloutOffsetPx = 60;

        /// <summary>
        /// Keeps where the live callout's box is — wherever the user dragged it — so the next callout
        /// opens on the same spot. <see cref="ICallout.Position"/> is asked first, and trusted only if it
        /// differs from what the add-in set (then SolidWorks itself reports the drag); otherwise the
        /// box's last known spot is kept: where it was put, moved along by any drag seen with the mouse.
        /// </summary>
        private void SaveCalloutPosition()
        {
            try
            {
                string how;
                var read = CalloutPosition(_currentCallout, out how);
                bool readMoved = read != null && (_calloutSetAt == null || !SamePoint(read, _calloutSetAt));
                var keep = readMoved ? read : _calloutAnchor;
                if (keep != null) _savedCalloutPos = keep;

                // Once per session: what Position gave back, and which value was kept.
                if (!_calloutPosLogged)
                {
                    _calloutPosLogged = true;
                    _log.Log("IdentificarRosca", "Assembly", read != null ? LogOutcome.Success : LogOutcome.Error,
                        "Callout.Position " + (read != null ? "= " + MmPoint(read) : "unreadable"),
                        how + "; saved " + (readMoved ? "Position" : "tracked spot")
                        + (keep != null ? " " + MmPoint(keep) : " (none)"));
                }
            }
            catch (Exception ex)
            {
                _log.Log("IdentificarRosca", "Assembly", LogOutcome.Error, "Callout position read failed", ex.ToString());
            }
        }

        /// <summary>
        /// Model-space position of a callout's box, or null, with <paramref name="how"/> telling how it
        /// was (or was not) obtained. The typed getter first; when it gives nothing, the same property
        /// late-bound through IDispatch, which may hand back the point as a bare array.
        /// </summary>
        private static double[] CalloutPosition(ICallout callout, out string how)
        {
            how = null;
            if (callout == null) { how = "no callout"; return null; }

            object raw = null;
            try { raw = callout.Position; how = raw == null ? "typed: null" : "typed"; }
            catch (Exception ex) { how = "typed: " + ex.GetType().Name + " " + ex.Message; }

            if (raw == null)
            {
                try
                {
                    raw = callout.GetType().InvokeMember("Position",
                        System.Reflection.BindingFlags.GetProperty, null, callout, null);
                    how += " | late: " + (raw == null ? "null" : raw.GetType().Name);
                }
                catch (Exception ex)
                {
                    var inner = ex.InnerException ?? ex;
                    how += " | late: " + inner.GetType().Name + " " + inner.Message;
                }
            }

            try
            {
                var xyz = raw as double[];
                if (xyz == null)
                {
                    var mp = raw as IMathPoint;
                    xyz = mp != null ? Try(() => mp.ArrayData) as double[] : null;
                }
                return xyz != null && xyz.Length >= 3 ? new[] { xyz[0], xyz[1], xyz[2] } : null;
            }
            finally { ComRelease.Release(raw); }
        }

        private static bool SamePoint(double[] a, double[] b)
        {
            double dx = a[0] - b[0], dy = a[1] - b[1], dz = a[2] - b[2];
            return dx * dx + dy * dy + dz * dz < 1e-14; // 0.0001 mm
        }

        private static string MmPoint(double[] p)
        {
            return Mm(p[0]) + "; " + Mm(p[1]) + "; " + Mm(p[2]) + " mm";
        }

        // ---- following a drag of the callout with the mouse -----------------------------------------

        // How far from the box's anchor (pixels) a button-down still counts as grabbing the box.
        private const double GrabHalfWidthPx = 300;
        private const double GrabRowHeightPx = 40;

        /// <summary>
        /// Listens to the left button in the active view, to follow the user dragging the callout.
        /// Best-effort: without it callouts still work, they just open where the last one was put.
        /// </summary>
        private void HookPickMouse(IModelDoc2 model)
        {
            try
            {
                using (var com = new ComScope())
                {
                    var view = com.Track(Try(() => model.ActiveView) as ModelView);
                    _pickMouse = view != null ? Try(() => view.GetMouse()) as Mouse : null;
                }
                _pickMouseEvents = _pickMouse as DMouseEvents_Event;
                if (_pickMouseEvents == null)
                {
                    _log.Log("IdentificarRosca", "Assembly", LogOutcome.Error, "No mouse events for the view");
                    return;
                }

                _mouseDownHandler = OnPickMouseDown;
                _mouseUpHandler = OnPickMouseUp;
                _pickMouseEvents.MouseLBtnDownNotify += _mouseDownHandler;
                _pickMouseEvents.MouseLBtnUpNotify += _mouseUpHandler;
            }
            catch (Exception ex)
            {
                _log.Log("IdentificarRosca", "Assembly", LogOutcome.Error, "Mouse hook failed", ex.ToString());
                UnhookPickMouse();
            }
        }

        private void UnhookPickMouse()
        {
            try { if (_pickMouseEvents != null && _mouseDownHandler != null) _pickMouseEvents.MouseLBtnDownNotify -= _mouseDownHandler; } catch { }
            try { if (_pickMouseEvents != null && _mouseUpHandler != null) _pickMouseEvents.MouseLBtnUpNotify -= _mouseUpHandler; } catch { }
            ComRelease.Release(_pickMouse); // _pickMouseEvents is the same wrapper
            _pickMouse = null;
            _pickMouseEvents = null;
            _mouseDownHandler = null;
            _mouseUpHandler = null;
            _mouseDownPx = null;
        }

        private int OnPickMouseDown(int x, int y, int wParam)
        {
            _mouseDownPx = _currentCallout != null ? new double[] { x, y } : null;
            _mouseDownSerial = _calloutSerial;
            return 0;
        }

        /// <summary>
        /// A left-button drag that started on the live callout's box moved the box by exactly the
        /// mouse's travel, so <see cref="_calloutAnchor"/> is moved along. Only credited when the same
        /// callout is still up with its entity still selected — a box selection or a click on another
        /// hole changes that — and the button went down near the box: dragging a component elsewhere
        /// must not move it.
        /// </summary>
        private int OnPickMouseUp(int x, int y, int wParam)
        {
            var down = _mouseDownPx;
            _mouseDownPx = null;
            if (down == null || !_pickActive) return 0;

            try
            {
                double dx = x - down[0], dy = y - down[1];
                if (dx * dx + dy * dy < 9) return 0; // a click, not a drag

                string why = null;
                double[] anchorPx = null;
                if (_currentCallout == null || _calloutAnchor == null || _mouseDownSerial != _calloutSerial) why = "another callout";
                else if (!IsCalloutEntitySelected()) why = "selection changed";
                else if ((anchorPx = ViewMap(_calloutAnchor, false)) == null) why = "no view";
                else
                {
                    double rows = _calloutLines != null ? _calloutLines.Count : 1;
                    if (Math.Abs(down[0] - anchorPx[0]) > GrabHalfWidthPx
                        || Math.Abs(down[1] - anchorPx[1]) > GrabRowHeightPx * (rows + 1)) why = "not on the callout";
                }

                if (why == null)
                {
                    var moved = ViewMap(new[] { anchorPx[0] + dx, anchorPx[1] + dy, anchorPx[2] }, true);
                    if (moved != null) _calloutAnchor = moved;
                }

                // Every remembered drag (rare), and the first ignored one of the session — enough to
                // tell from the log whether drags are seen at all, and why one was refused.
                if (why == null || !_dragLogged)
                {
                    if (why != null) _dragLogged = true;
                    _log.Log("IdentificarRosca", "Assembly", why == null ? LogOutcome.Success : LogOutcome.Cancel,
                        why == null ? "Callout drag followed" : "Drag ignored: " + why,
                        "down " + (int)down[0] + "," + (int)down[1] + " up " + x + "," + y
                        + (anchorPx != null ? " box " + (int)anchorPx[0] + "," + (int)anchorPx[1] : ""));
                }
            }
            catch (Exception ex)
            {
                _log.Log("IdentificarRosca", "Assembly", LogOutcome.Error, "Callout drag tracking failed", ex.ToString());
            }
            return 0;
        }

        /// <summary>
        /// Where the FIRST callout opens, before any position was saved: a fixed offset on screen from
        /// <paramref name="pick"/>, at the click's own depth so the box sits in the plane of the hole.
        /// Null when there is no view to map through.
        /// </summary>
        private double[] CalloutAnchor(double[] pick)
        {
            var px = ViewMap(pick, false); // pixels: x right, y DOWN, plus depth
            if (px == null) return null;

            return ViewMap(new[] { px[0] + DefaultCalloutOffsetPx, px[1] - DefaultCalloutOffsetPx, px[2] }, true);
        }

        private void SetCalloutPosition(ICallout callout, double[] at)
        {
            using (var com = new ComScope())
            {
                var math = com.Track(_sw.GetMathUtility() as MathUtility);
                var pt = math != null ? com.Track(Try(() => math.CreatePoint(at)) as MathPoint) : null;
                if (pt == null) return;
                try { callout.Position = pt; }
                catch (Exception ex)
                {
                    _log.Log("IdentificarRosca", "Assembly", LogOutcome.Error, "Callout position set failed", ex.ToString());
                }
            }
        }

        /// <summary>
        /// Maps a model-space point to the active view's SCREEN pixels (<see cref="IModelView.Transform"/>:
        /// origin at the view's top-left corner, x right, y down, z depth), or back with
        /// <paramref name="toModel"/>. Null when there is no view.
        /// </summary>
        private double[] ViewMap(double[] p, bool toModel)
        {
            var model = _pickModel;
            if (model == null || p == null) return null;

            using (var com = new ComScope())
            {
                var view = com.Track(Try(() => model.ActiveView) as ModelView);
                var toView = view != null ? com.Track(Try(() => view.Transform) as MathTransform) : null;
                var xform = toModel && toView != null ? com.Track(Try(() => toView.Inverse()) as MathTransform) : toView;
                if (xform == null) return null;

                var math = com.Track(_sw.GetMathUtility() as MathUtility);
                var pt = math != null ? com.Track(Try(() => math.CreatePoint(p)) as MathPoint) : null;
                var res = pt != null ? com.Track(Try(() => pt.MultiplyTransform(xform)) as MathPoint) : null;
                var xyz = res != null ? Try(() => res.ArrayData) as double[] : null;
                return xyz != null && xyz.Length >= 3 ? new[] { xyz[0], xyz[1], xyz[2] } : null;
            }
        }

        /// <summary>
        /// Brings the live callout's text up to date WITHOUT rebuilding it (see
        /// <see cref="RefreshCalloutFromSelection"/> for why it must not be torn down). Nothing is
        /// touched when the text is unchanged — the common case, every spurious selection event of a
        /// drag. Returns false when the row count differs: the callout then has to be replaced.
        /// </summary>
        private bool UpdateCalloutText(HoleDescription desc)
        {
            var lines = desc.Lines;
            if (_calloutLines != null && SameLines(_calloutLines, lines)) return true;
            if (_currentCallout == null || _calloutLines == null || _calloutLines.Count != lines.Count) return false;

            try
            {
                for (int i = 0; i < lines.Count; i++)
                {
                    var parts = lines[i].Split(new[] { '|' }, 2);
                    _currentCallout.set_Label2(i, parts[0]);
                    _currentCallout.set_Value(i, parts.Length > 1 ? parts[1] : string.Empty);
                }
                _calloutLines = new List<string>(lines);
                try { _pickModel?.GraphicsRedraw2(); } catch { }
                return true;
            }
            catch (Exception ex)
            {
                _log.Log("IdentificarRosca", "Assembly", LogOutcome.Error, "Callout update failed", ex.ToString());
                return true; // keep the live callout rather than tearing it down
            }
        }

        private static bool SameLines(List<string> a, List<string> b)
        {
            if (a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++)
            {
                if (!string.Equals(a[i], b[i], StringComparison.Ordinal)) return false;
            }
            return true;
        }

        // ---- small helpers -------------------------------------------------------------------------

        private static string Mm(double metres)
        {
            return (metres * 1000.0).ToString("0.##", CultureInfo.CurrentCulture);
        }

        private static double FirstPositive(params double[] values)
        {
            foreach (var v in values)
            {
                if (v > 0) return v;
            }
            return 0;
        }

        /// <summary>True when both RCWs wrap the same underlying COM object (canonical IUnknown).</summary>
        private static bool SameCom(object a, object b)
        {
            if (a == null || b == null) return false;
            IntPtr pa = IntPtr.Zero, pb = IntPtr.Zero;
            try
            {
                pa = Marshal.GetIUnknownForObject(a);
                pb = Marshal.GetIUnknownForObject(b);
                return pa == pb;
            }
            catch { return false; }
            finally
            {
                if (pa != IntPtr.Zero) Marshal.Release(pa);
                if (pb != IntPtr.Zero) Marshal.Release(pb);
            }
        }

        private static string Safe(Func<string> get)
        {
            try { return get(); } catch { return null; }
        }

        private static double SafeD(Func<double> get)
        {
            try { return get(); } catch { return 0; }
        }

        private static int SafeI(Func<int> get)
        {
            try { return get(); } catch { return 0; }
        }

        private static object Try(Func<object> get)
        {
            try { return get(); } catch { return null; }
        }
    }

    /// <summary>
    /// Callout handler. Values are informational (read-only), so any attempted edit is rejected. Only
    /// required because <see cref="ISelectionMgr.CreateCallout2"/> needs a handler.
    ///
    /// MUST be public + COM-visible: the assembly is <c>[assembly: ComVisible(false)]</c>, so without
    /// it SolidWorks cannot marshal the handler and the callout never appears. The default class
    /// interface (AutoDispatch) is kept ON PURPOSE: CreateCallout2 takes the handler as <c>object</c>,
    /// which marshals as IDispatch, so the CCW must expose IDispatch — <c>ClassInterfaceType.None</c>
    /// removes it and makes CreateCallout2 throw InvalidCastException. The explicitly implemented
    /// <see cref="ISwCalloutHandler"/> is still reachable via QueryInterface for the callback.
    /// </summary>
    [ComVisible(true)]
    public sealed class HoleCalloutHandler : ISwCalloutHandler
    {
        public bool OnStringValueChanged(object pManipulator, int rowID, string text)
        {
            return false; // values are read-only
        }
    }
}
