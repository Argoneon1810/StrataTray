using System;
using System.Drawing;
using System.Windows.Forms;
using StrataTray.UI;

namespace StrataTray.Tests
{
    // Sizes and fonts per DPI, and a laid-out window moving to a monitor with another DPI. No real monitor is needed:
    // the window is told the DPI changed, as WM_DPICHANGED would.
    static class DpiTests
    {
        public static void RunAll(Action<string, Action> run)
        {
            run("UiScale_SizesAndFontsFollowDpi", TestScale);
            run("ScaledForm_RescalesLaidOutWindow", TestRescale);
        }

        static void TestScale()
        {
            var at96 = Ui.At(96);
            var at144 = Ui.At(144);
            Assert(Ui.At(96) == at96 && Ui.At(144) == at144, "one set per DPI");
            Assert(Ui.At(0) == at96 && Ui.At(5000) == at96, "a DPI that makes no sense is 96");
            Assert(at96.S(10) == 10 && at144.S(10) == 15 && Ui.At(120).S(8) == 10, "sizes follow the DPI");

            // the same text size as the old fonts in points at 96 DPI, and 1.5 times that at 144
            Assert(at96.Label.Unit == GraphicsUnit.Pixel && Math.Abs(at96.Label.Size - 8.5f * 96 / 72) < 0.01f, "Label at 96: " + at96.Label.Size);
            Assert(Math.Abs(at144.Label.Size - at96.Label.Size * 1.5f) < 0.01f, "Label at 144: " + at144.Label.Size);
            Assert(Math.Abs(at144.Body.Size - 9f * 144 / 72) < 0.01f, "Body at 144: " + at144.Body.Size);

            Assert(at96.FontAt(at96.Title, at144) == at144.Title && at96.FontAt(at96.Glyph, at144) == at144.Glyph, "known fonts map across");
            using (var other = new Font("Segoe UI", 12f, FontStyle.Bold, GraphicsUnit.Pixel))
            {
                var moved = at96.FontAt(other, at144);
                Assert(moved.Unit == GraphicsUnit.Pixel && Math.Abs(moved.Size - 18f) < 0.01f && moved.Bold, "another font is scaled: " + moved.Size);
            }
            Assert(at96.FontAt(at96.Label, at96) == at96.Label, "the same DPI changes nothing");
        }

        sealed class Probe : ScaledForm
        {
            public readonly Button Button;
            public readonly ListBox List;
            public readonly Label Caption;

            public Probe()
            {
                ui = Ui.At(96);
                Font = ui.Body;
                ClientSize = new Size(ui.S(300), ui.S(200));
                Button = new Button { Left = ui.S(10), Top = ui.S(20), Width = ui.S(100), Height = ui.S(30) };
                List = new ListBox { Left = ui.S(10), Top = ui.S(60), Width = ui.S(120), Height = ui.S(100), DrawMode = DrawMode.OwnerDrawFixed, ItemHeight = ui.S(24) };
                Caption = new Label { Left = ui.S(150), Top = ui.S(20), Width = ui.S(120), Height = ui.S(18), Font = ui.Unit };
                Controls.Add(Button);
                Controls.Add(List);
                Controls.Add(Caption);
            }

            public UiScale Current { get { return ui; } }

            public void MoveTo(int dpi)
            {
                var from = ui;
                ui = Ui.At(dpi);
                RescaleContent(from, ui, new Rectangle(500, 400, 10, 10));
            }
        }

        static void TestRescale()
        {
            using (var f = new Probe())
            {
                f.MoveTo(144);
                Assert(f.Current == Ui.At(144), "the window has the new scale");
                Assert(f.ClientSize == new Size(450, 300), "the window grows by the ratio: " + f.ClientSize);
                Assert(f.Location == new Point(500, 400), "the window goes where Windows suggests: " + f.Location);
                Assert(f.Button.Bounds == new Rectangle(15, 30, 150, 45), "a control grows by the ratio: " + f.Button.Bounds);
                Assert(f.List.ItemHeight == 36, "owner-drawn rows grow: " + f.List.ItemHeight);
                Assert(f.Font == Ui.At(144).Body && f.Button.Font == Ui.At(144).Body, "the window's font is swapped and inherited");
                Assert(f.Caption.Font == Ui.At(144).Unit, "a control's own font is swapped");

                f.MoveTo(96);
                Assert(f.ClientSize == new Size(300, 200) && f.Button.Bounds == new Rectangle(10, 20, 100, 30) && f.List.ItemHeight == 24,
                    "coming back restores the sizes: " + f.ClientSize + " " + f.Button.Bounds + " " + f.List.ItemHeight);
                Assert(f.Caption.Font == Ui.At(96).Unit, "and the fonts");
            }
        }

        static void Assert(bool condition, string message)
        {
            if (!condition) throw new Exception(message);
        }
    }
}
