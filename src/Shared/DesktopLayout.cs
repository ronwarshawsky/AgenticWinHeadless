using System.Drawing;

namespace BgDesk;

public static class DesktopLayout
{
    public static List<Rectangle> Slots(Rectangle screen)
    {
        int w = Common.TileWidth, h = Common.TileHeight, gap = Common.TileGap;
        var columns = (screen.Width - gap) / (w + gap);
        var rows = (screen.Height - Common.TaskbarAllowance - gap) / (h + gap);
        if (columns < 1 || rows < 1) return [];
        var tiles = new List<Rectangle>();
        for (var row = 0; row < rows; row++)
            for (var column = 0; column < columns; column++)
                tiles.Add(new Rectangle(screen.X + gap + column * (w + gap), screen.Y + gap + row * (h + gap), w, h));
        return tiles.Take(Common.TileColumns * Common.TileRows).ToList();
    }

    public static bool Preserves(IEnumerable<(int Slot, Rectangle Tile)> occupied, IReadOnlyList<Rectangle> next) =>
        occupied.All(item => item.Slot >= 0 && item.Slot < next.Count && next[item.Slot] == item.Tile);
}
