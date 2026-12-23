using System.Drawing;
using System.Windows.Forms;
using Grasshopper.GUI;
using Grasshopper.GUI.Canvas;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Attributes;

namespace Redback.Components.AgentBridge
{
    /// <summary>
    /// Component body with a stack of clickable buttons under the parameters.
    /// Buttons behave like normal UI buttons: they look pressed while the mouse is held,
    /// and the action fires on release only if the cursor is still over the same button.
    /// </summary>
    internal interface IButtonOwner
    {
        int ButtonCount { get; }
        string ButtonLabel(int index);
        void OnButton(int index);
    }

    internal sealed class AgentBridgeAttributes : GH_ComponentAttributes
    {
        const int ButtonHeight = 20, Pad = 4;
        readonly IButtonOwner _owner;
        readonly RectangleF[] _buttons;
        int _pressed = -1;   // button the mouse went down on, or -1
        int _hover = -1;     // button under the cursor while the mouse is held, or -1

        public AgentBridgeAttributes(GH_Component owner) : base(owner) { _owner = (IButtonOwner)owner; _buttons = new RectangleF[_owner.ButtonCount]; }

        protected override void Layout()
        {
            base.Layout();
            var b = Bounds;
            float top = b.Bottom + Pad / 2f;
            for (int i = 0; i < _buttons.Length; i++)
                _buttons[i] = new RectangleF(b.X + Pad, top + i * (ButtonHeight + Pad), b.Width - 2 * Pad, ButtonHeight);
            Bounds = new RectangleF(b.X, b.Y, b.Width, b.Height + Pad / 2f + _buttons.Length * (ButtonHeight + Pad));
        }

        int HitTest(PointF p)
        {
            for (int i = 0; i < _buttons.Length; i++)
                if (_buttons[i].Contains(p)) return i;
            return -1;
        }

        protected override void Render(GH_Canvas canvas, Graphics graphics, GH_CanvasChannel channel)
        {
            base.Render(canvas, graphics, channel);
            if (channel != GH_CanvasChannel.Objects) return;

            for (int i = 0; i < _buttons.Length; i++)
            {
                bool down = i == _pressed && i == _hover;   // held and still over it
                var r = Rectangle.Round(_buttons[i]);
                if (down) r.Offset(0, 1);                   // sink the button one pixel

                var palette = down ? GH_Palette.Grey : GH_Palette.Black;
                var capsule = GH_Capsule.CreateTextCapsule(r, r, palette, _owner.ButtonLabel(i), 2, down ? 0 : 3);
                capsule.Render(graphics, Selected, Owner.Locked, false);
                capsule.Dispose();
            }
        }

        public override GH_ObjectResponse RespondToMouseDown(GH_Canvas sender, GH_CanvasMouseEvent e)
        {
            if (e.Button == MouseButtons.Left)
            {
                int i = HitTest(e.CanvasLocation);
                if (i >= 0)
                {
                    _pressed = _hover = i;
                    sender.Invalidate();
                    return GH_ObjectResponse.Capture;   // keep receiving move/up events until release
                }
            }
            return base.RespondToMouseDown(sender, e);
        }

        public override GH_ObjectResponse RespondToMouseMove(GH_Canvas sender, GH_CanvasMouseEvent e)
        {
            int i = HitTest(e.CanvasLocation);
            if (i != _hover)
            {
                _hover = i;
                sender.Invalidate();
            }
            if (_pressed >= 0) return GH_ObjectResponse.Capture;
            return i >= 0 ? GH_ObjectResponse.Handled : base.RespondToMouseMove(sender, e);
        }

        public override GH_ObjectResponse RespondToMouseUp(GH_Canvas sender, GH_CanvasMouseEvent e)
        {
            if (_pressed >= 0)
            {
                int pressed = _pressed;
                bool fire = HitTest(e.CanvasLocation) == pressed;   // released over the same button
                _pressed = -1;
                _hover = HitTest(e.CanvasLocation);
                sender.Invalidate();
                sender.Refresh();                                   // show the released state before any dialog opens
                if (fire) _owner.OnButton(pressed);
                return GH_ObjectResponse.Release;
            }
            return base.RespondToMouseUp(sender, e);
        }
    }
}
