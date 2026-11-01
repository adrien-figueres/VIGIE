using System.Windows;
using System.Windows.Media;

namespace Vigie.Visual
{
    /// <summary>Thème Sobre : un fond uni, sans aucune boucle de rendu.</summary>
    public sealed class PlainScene : Scene
    {
        private readonly SolidColorBrush _fill;

        public PlainScene(Vigie.Core.ThemeDef t)
        {
            _fill = Vigie.Core.ThemeManager.Brush(t.Bg);
        }

        public override void Draw(DrawingContext dc, in SceneInput i) => dc.DrawRectangle(_fill, null, new Rect(0, 0, W, H));
    }
}
