using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Events;

namespace PointDeviation
{
    /// <summary>
    /// Voce 319: registro dei salti della camera. A ogni Idling si legge l'inquadratura della vista attiva (angoli dello
    /// zoom e, in 3D, la direzione); se da una lettura alla successiva, a meno di 1,5 s di distanza, il centro si sposta
    /// di piu' di una volta e mezza la larghezza inquadrata, la larghezza cambia di piu' di 3 volte o la direzione ruota
    /// di piu' di 60 gradi, si scrive una riga [Camera] con l'inquadratura prima e dopo, la selezione e le ultime cose
    /// fatte dal plugin (ridisegni chiesti a Revit, selezione cambiata, zoom). Serve a capire se un salto della vista
    /// segue un'azione del plugin o no. Solo lettura: non cambia niente.
    /// </summary>
    internal static class CamWatch
    {
        private sealed class Sample { public long View; public XYZ C; public double W; public XYZ Dir; public XYZ Eye; public bool Persp; public int At; }
        private static Sample _last;
        private static int _lastLog, _lastPoll;
        private static readonly LinkedList<KeyValuePair<int, string>> _acts = new LinkedList<KeyValuePair<int, string>>();
        private static int _selAt; private static int _selN = -1;
        private static readonly object _lock = new object();

        /// <summary>Un'azione del plugin che puo' toccare la vista (ridisegno, selezione, zoom).</summary>
        public static void Note(string what)
        {
            lock (_lock)
            {
                _acts.AddLast(new KeyValuePair<int, string>(Environment.TickCount, what));
                while (_acts.Count > 8) _acts.RemoveFirst();
            }
        }

        public static void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            try { _selAt = Environment.TickCount; _selN = e.GetSelectedElements().Count; } catch { }
        }

        public static void Tick(UIApplication app)
        {
            if (AdvancedSettings.Current.NoCamJumpLog) return;
            int now = Environment.TickCount;
            if (now - _lastPoll < 40) return;
            _lastPoll = now;
            try
            {
                UIDocument ud = app != null ? app.ActiveUIDocument : null;
                View v = ud != null ? ud.ActiveView : null;
                if (v == null) return;
                UIView uiv = null;
                foreach (UIView u in ud.GetOpenUIViews()) if (u.ViewId == v.Id) { uiv = u; break; }
                if (uiv == null) return;
                IList<XYZ> c = uiv.GetZoomCorners();
                var s = new Sample { View = v.Id.Value, C = (c[0] + c[1]) / 2, W = c[0].DistanceTo(c[1]), At = now };
                var v3 = v as View3D;
                if (v3 != null) { try { ViewOrientation3D o = v3.GetOrientation(); s.Dir = o.ForwardDirection; s.Eye = o.EyePosition; s.Persp = v3.IsPerspective; } catch { } }
                Sample p = _last;
                _last = s;
                if (p == null || p.View != s.View || p.W <= 1e-6) return;
                int dt = s.At - p.At;
                if (dt > 1500) return;
                double move = p.C.DistanceTo(s.C) / p.W;
                double ratio = s.W / p.W;
                double ang = 0;
                if (p.Dir != null && s.Dir != null) ang = Math.Acos(Math.Max(-1.0, Math.Min(1.0, p.Dir.DotProduct(s.Dir)))) * 180 / Math.PI;
                // voce 322: in prospettiva GetZoomCorners giace sul piano del pivot d'orbita, che Revit sposta da solo quando
                // cambia l'elemento sotto il mouse o selezionato senza che occhio e direzione si siano mossi
                if (s.Persp && p.Persp && s.Eye != null && p.Eye != null && p.Eye.DistanceTo(s.Eye) < 0.05 * p.W && ang < 2.0) return;
                // voce 323: in 3D orbita attorno a un modello distante sposta GetZoomCorners lungo un arco ampio anche con
                // una rotazione normale di mouse: si misura la distanza minima tra i due raggi di vista (pivot d'orbita).
                double effMove = move;
                if (p.Dir != null && s.Dir != null && ang >= 2.0)
                {
                    XYZ d1 = p.Dir.Normalize(), d2 = s.Dir.Normalize(), w0 = p.C - s.C;
                    double b = d1.DotProduct(d2), denom = 1.0 - b * b;
                    if (denom > 1e-4)
                    {
                        double maxD = Math.Max(2000.0, 30.0 * p.W);
                        double t1 = Math.Max(-maxD, Math.Min(maxD, (b * d2.DotProduct(w0) - d1.DotProduct(w0)) / denom));
                        double t2 = Math.Max(-maxD, Math.Min(maxD, (d2.DotProduct(w0) - b * d1.DotProduct(w0)) / denom));
                        effMove = (p.C + d1 * t1).DistanceTo(s.C + d2 * t2) / p.W;
                    }
                }
                bool rotJump = ang > 60 && (dt < 200 || ang > 35.0 + 0.12 * dt);
                bool jump = effMove > 1.5 || ratio > 3 || ratio < 1.0 / 3 || rotJump;
                if (!jump || s.At - _lastLog < 1000) return;
                _lastLog = s.At;
                string acts;
                lock (_lock)
                    acts = _acts.Count == 0 ? "nessuna" : string.Join(", ", _acts.Reverse().Select(a => a.Value + " " + (s.At - a.Key) + " ms fa"));
                int sel = 0; try { sel = ud.Selection.GetElementIds().Count; } catch { }
                Log.Write("Camera", string.Format("salto della vista «{0}» in {1} ms: centro spostato di {2:F1} volte la larghezza inquadrata ({3:F1} -> {4:F1} ft), larghezza x{5:F2}, rotazione {6:F0} gradi; elementi selezionati {7} (selezione cambiata {8}); ultime azioni del plugin: {9} (voce 319)",
                    v.Name, dt, move, p.W, s.W, ratio, ang, sel, _selN < 0 ? "mai" : (s.At - _selAt) + " ms fa", acts));
            }
            catch { }
        }
    }
}
