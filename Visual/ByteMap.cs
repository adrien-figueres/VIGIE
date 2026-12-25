using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Vigie.Core;

namespace Vigie.Visual
{
    /// <summary>
    /// Empreinte visuelle d'un fichier : l'entropie de Shannon le long du fichier, dessinée comme une onde
    /// (hauteur et couleur suivent le désordre), et les 256 valeurs d'octets en spectre.
    /// Du texte, du code et du chiffré y ont des silhouettes reconnaissables d'un coup d'œil.
    /// </summary>
    public sealed class ByteMap : FrameworkElement
    {
        private const double SpectrumShare = .30, Gap = 18, CaptionH = 16;

        public sealed class Mark
        {
            public string Label;
            public long Offset, Size;
        }

        private float[] _blocks = new float[0];
        private int _done;
        private long _blockSize, _total;
        private long[] _hist = new long[256];
        private List<Mark> _marks = new List<Mark>();
        private Point? _mouse;

        private SolidColorBrush[] _ramp;

        public ByteMap()
        {
            ThemeManager.Changed += () =>
            {
                _ramp = null;
                InvalidateVisual();
            };
        }

        public void SetData(float[] blocks, int done, long blockSize, long total, long[] hist)
        {
            _blocks = blocks;
            _done = done;
            _blockSize = blockSize;
            _total = total;
            _hist = hist;
            InvalidateVisual();
        }

        public void SetMarks(List<Mark> marks)
        {
            _marks = marks ?? new List<Mark>();
            InvalidateVisual();
        }

        public void Reset()
        {
            _blocks = new float[0];
            _done = 0;
            _total = 0;
            _hist = new long[256];
            _marks = new List<Mark>();
            InvalidateVisual();
        }

        // Rampe froide à chaude : 0 (vide) → accent2 → accent → alerte → danger (8 = indistinguable du hasard).
        public static Color Ramp(double e)
        {
            var t = ThemeManager.Current;
            var cold = ThemeManager.Mix(t.Bg, t.Accent2, t.Light ? .55 : .5);
            if (e < 1)
            {
                return ThemeManager.Mix(ThemeManager.Mix(t.Bg, t.Dim, .4), cold, e);
            }
            if (e < 4.5)
            {
                return ThemeManager.Mix(cold, t.Accent2, (e - 1) / 3.5);
            }
            if (e < 6.2)
            {
                return ThemeManager.Mix(t.Accent2, t.Accent, (e - 4.5) / 1.7);
            }
            if (e < 7.4)
            {
                return ThemeManager.Mix(t.Accent, t.Warn, (e - 6.2) / 1.2);
            }
            return ThemeManager.Mix(t.Warn, t.Bad, Math.Min(1, (e - 7.4) / .55));
        }

        private SolidColorBrush[] Brushes_()
        {
            if (_ramp != null)
            {
                return _ramp;
            }
            _ramp = new SolidColorBrush[65];
            for (var i = 0; i <= 64; i++)
            {
                _ramp[i] = ThemeManager.Brush(Ramp(i / 8.0));
            }
            return _ramp;
        }

        private Rect WaveRect => new Rect(0, 0, Math.Max(10, ActualWidth * (1 - SpectrumShare) - Gap), Math.Max(10, ActualHeight - CaptionH));
        private Rect SpecRect
        {
            get
            {
                var x = ActualWidth * (1 - SpectrumShare);
                return new Rect(x, 0, Math.Max(10, ActualWidth - x), Math.Max(10, ActualHeight - CaptionH));
            }
        }

        protected override void OnRender(DrawingContext dc)
        {
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
            if (ActualWidth < 80 || ActualHeight < 40)
            {
                return;
            }
            var t = ThemeManager.Current;
            var ppd = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            DrawWave(dc, t, ppd);
            DrawSpectrum(dc, t, ppd);
            DrawTip(dc, t, ppd);
        }

        private void DrawWave(DrawingContext dc, ThemeDef t, double ppd)
        {
            var r = WaveRect;
            var ramp = Brushes_();
            var mid = r.Y + r.Height / 2;
            var dim = ThemeManager.Brush(t.Dim, .10);
            dc.DrawRoundedRectangle(ThemeManager.Brush(t.Dim, .05), null, r, 6, 6);

            // Repères de lecture : plein cadre = 8 bits/octet, hasard ou chiffré.
            var guide = new Pen(dim, 1);
            guide.Freeze();
            dc.DrawLine(guide, new Point(r.X, mid), new Point(r.Right, mid));
            foreach (var e in new[] { 6.0, 8.0 })
            {
                var dy = e / 8 * (r.Height / 2 - 3);
                dc.DrawLine(guide, new Point(r.X, mid - dy), new Point(r.Right, mid - dy));
                dc.DrawLine(guide, new Point(r.X, mid + dy), new Point(r.Right, mid + dy));
            }

            if (_blocks.Length == 0)
            {
                return;
            }
            const double Step = 3.0, Bar = 2.0;
            var s = VisualTreeHelper.GetDpi(this).DpiScaleX;
            var cols = (int)(r.Width / Step);
            var totalBlocks = _blocks.Length;
            for (var c = 0; c < cols; c++)
            {
                var b0 = (int)((long)c * totalBlocks / cols);
                var b1 = Math.Max(b0 + 1, (int)((long)(c + 1) * totalBlocks / cols));
                if (b0 >= _done)
                {
                    break;
                }
                double max = 0, sum = 0;
                var n = 0;
                for (var b = b0; b < b1 && b < _done; b++)
                {
                    max = Math.Max(max, _blocks[b]);
                    sum += _blocks[b];
                    n++;
                }
                var v = sum / Math.Max(1, n);
                var h = Math.Max(1, max / 8 * (r.Height / 2 - 3));
                // Colonnes calées sur le pixel physique : sinon l'anticrénelage crée un moiré.
                var px = Math.Round((r.X + c * Step) * s) / s;
                dc.DrawRectangle(ramp[(int)Math.Max(0, Math.Min(64, v * 8))], null, new Rect(px, mid - h, Math.Round(Bar * s) / s, h * 2));
            }

            if (_done < totalBlocks)
            {
                var x = r.X + (double)_done / totalBlocks * r.Width;
                var cursor = new Pen(ThemeManager.Brush(t.Accent), 1.5);
                cursor.Freeze();
                dc.DrawLine(cursor, new Point(x, r.Y), new Point(x, r.Bottom));
            }

            var line = new Pen(ThemeManager.Brush(t.Text, .35), 1);
            line.Freeze();
            foreach (var m in _marks)
            {
                if (_total <= 0 || m.Size <= 0)
                {
                    continue;
                }
                var x = r.X + (double)m.Offset / _total * r.Width;
                var x2 = Math.Min(r.Right, r.X + (double)(m.Offset + m.Size) / _total * r.Width);
                dc.DrawLine(line, new Point(x, r.Bottom - 1), new Point(x, r.Bottom + 4));
                if (x2 - x < 26)
                {
                    continue;
                }
                var ft = Txt(m.Label, 9.5, ThemeManager.Brush(t.Dim), ppd);
                ft.MaxTextWidth = x2 - x - 3;
                ft.MaxLineCount = 1;
                ft.Trimming = TextTrimming.CharacterEllipsis;
                dc.DrawText(ft, new Point(x + 3, r.Bottom + 1));
            }
        }

        private void DrawSpectrum(DrawingContext dc, ThemeDef t, double ppd)
        {
            var r = SpecRect;
            dc.DrawRoundedRectangle(ThemeManager.Brush(t.Dim, .05), null, r, 6, 6);
            long max = 1;
            for (var i = 0; i < 256; i++)
            {
                if (_hist[i] > max)
                {
                    max = _hist[i];
                }
            }
            // Racine carrée : sinon 0x00 écrase tout le reste sur un binaire.
            var scale = (r.Height - 6) / Math.Sqrt(max);
            var bw = r.Width / 256;
            var control = ThemeManager.Brush(t.Dim, .85);
            var print = ThemeManager.Brush(t.Accent);
            var high = ThemeManager.Brush(t.Accent2);
            var edge = ThemeManager.Brush(t.Warn);
            for (var i = 0; i < 256; i++)
            {
                if (_hist[i] == 0)
                {
                    continue;
                }
                var h = Math.Max(1, Math.Sqrt(_hist[i]) * scale);
                var b = i == 0 || i == 255 ? edge : i >= 0x20 && i < 0x7F ? print : i >= 0x80 ? high : control;
                dc.DrawRectangle(b, null, new Rect(r.X + i * bw, r.Bottom - 3 - h, Math.Max(.8, bw - .2), h));
            }
            var cap = ThemeManager.Brush(t.Dim);
            foreach (var (label, v) in new[] { ("00", 0), ("20", 0x20), ("7F", 0x7F), ("FF", 0xFF) })
            {
                var ft = Txt(label, 9.5, cap, ppd);
                var x = Math.Min(r.Right - ft.Width, r.X + v * bw);
                dc.DrawText(ft, new Point(x, r.Bottom + 2));
            }
        }

        private void DrawTip(DrawingContext dc, ThemeDef t, double ppd)
        {
            if (_mouse == null)
            {
                return;
            }
            var m = _mouse.Value;
            string text = null;
            var wave = WaveRect;
            var spec = SpecRect;
            if (wave.Contains(m) && _blocks.Length > 0 && _done > 0)
            {
                var b = (int)((m.X - wave.X) / wave.Width * _blocks.Length);
                b = Math.Max(0, Math.Min(_blocks.Length - 1, b));
                if (b < _done)
                {
                    var o = b * _blockSize;
                    text = "Décalage 0x" + o.ToString("X") + "  (" + Fmt.Size(o) + ")\nEntropie " + _blocks[b].ToString("0.00", CultureInfo.CurrentCulture) + " / 8 · " + Label(_blocks[b]);
                    foreach (var mk in _marks)
                    {
                        if (o >= mk.Offset && o < mk.Offset + mk.Size)
                        {
                            text += "\nSection " + mk.Label;
                        }
                    }
                }
            }
            else if (spec.Contains(m))
            {
                var v = (int)((m.X - spec.X) / spec.Width * 256);
                v = Math.Max(0, Math.Min(255, v));
                var ch = v >= 0x20 && v < 0x7F ? "  « " + (char)v + " »" : "";
                text = "Octet 0x" + v.ToString("X2") + ch + "\n" + _hist[v].ToString("N0") + " occurrences";
            }
            if (text == null)
            {
                return;
            }
            var ft = Txt(text, 11.5, ThemeManager.Brush(t.Text), ppd);
            ft.MaxTextWidth = 280;
            var w = ft.Width + 18;
            var h = ft.Height + 12;
            var x = m.X + 14 + w > ActualWidth ? m.X - w - 8 : m.X + 14;
            var y = Math.Max(2, Math.Min(ActualHeight - h - 2, m.Y - h / 2));
            var pen = new Pen(ThemeManager.Brush(t.Text, .16), 1);
            pen.Freeze();
            dc.DrawRoundedRectangle(ThemeManager.Brush(t.Bg, .96), pen, new Rect(x, y, w, h), 7, 7);
            dc.DrawText(ft, new Point(x + 9, y + 6));
        }

        private static string Label(double e)
        {
            if (e < .5)
            {
                return "vide ou répétitif";
            }
            if (e < 4.5)
            {
                return "texte ou données structurées";
            }
            if (e < 6.8)
            {
                return "code ou données mêlées";
            }
            if (e < 7.6)
            {
                return "très dense";
            }
            return "compressé ou chiffré";
        }

        private static readonly Typeface Face = new Typeface(AppFonts.Ui, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

        private static FormattedText Txt(string s, double size, Brush b, double ppd)
#pragma warning disable CS0618
            => new FormattedText(s, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Face, size, b, ppd);
#pragma warning restore CS0618

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            _mouse = e.GetPosition(this);
            InvalidateVisual();
        }

        protected override void OnMouseLeave(MouseEventArgs e)
        {
            base.OnMouseLeave(e);
            _mouse = null;
            InvalidateVisual();
        }
    }

    /// <summary>Rampe d'entropie pour la légende, dans les couleurs de la carte.</summary>
    public sealed class ByteMapLegend : FrameworkElement
    {
        public ByteMapLegend() { ThemeManager.Changed += InvalidateVisual; }

        protected override void OnRender(DrawingContext dc)
        {
            var w = ActualWidth;
            var h = ActualHeight;
            if (w < 2)
            {
                return;
            }
            var cols = (int)w;
            for (var i = 0; i < cols; i++)
            {
                var e = (double)i / cols * 8;
                dc.DrawRectangle(ThemeManager.Brush(ByteMap.Ramp(e)), null, new Rect(i, 0, 1.4, h));
            }
        }
    }
}
