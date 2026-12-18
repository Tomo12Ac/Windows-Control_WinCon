using System.Drawing;
using System.Globalization;

namespace WinCon;

internal sealed record ScreenRequest(DisplayMonitor Monitor, Rectangle Crop, Size Output, bool Jpeg, int Quality)
{
    private static DesktopApiError Invalid() => new("invalid_request", "Invalid screen parameters.");

    public static ScreenRequest Parse(IQueryCollection query, DisplayLayout layout, bool allowLegacy = false)
    {
        if (allowLegacy && !query.Keys.Any(key => key.ToLowerInvariant() is "x" or "y" or "width" or "height"
                or "output_width" or "output_height" or "keep_aspect" or "format" or "quality"))
        {
            var values = query["monitor"];
            if (values.Count != 1 || !int.TryParse(values[0], NumberStyles.None, CultureInfo.InvariantCulture, out int index))
                throw Invalid();
            var full = layout.Find(index);
            return new(full, new(0, 0, full.Width, full.Height), new(full.Width, full.Height), false, 0);
        }
        foreach (var (key, values) in query)
            if (values.Count != 1 || key is not ("monitor" or "x" or "y" or "width" or "height"
                or "output_width" or "output_height" or "keep_aspect" or "format" or "quality"))
                throw Invalid();

        int? Number(string key)
        {
            if (!query.TryGetValue(key, out var values)) return null;
            if (!int.TryParse(values[0], NumberStyles.None, CultureInfo.InvariantCulture, out int n))
                throw Invalid();
            return n;
        }

        var monitor = layout.Find(Number("monitor") ?? throw Invalid());
        int? x = Number("x"), y = Number("y"), w = Number("width"), h = Number("height");
        var crop = new Rectangle(0, 0, monitor.Width, monitor.Height);
        if (x != null || y != null || w != null || h != null)
        {
            if (x == null || y == null || w is not > 0 || h is not > 0 ||
                x > monitor.Width - w || y > monitor.Height - h) throw Invalid();
            crop = new Rectangle(x.Value, y.Value, w.Value, h.Value);
        }

        int? width = Number("output_width"), height = Number("output_height");
        bool aspect = query["keep_aspect"].FirstOrDefault() switch
        {
            null or "true" => true,
            "false" => false,
            _ => throw Invalid()
        };
        if (width == 0 || height == 0 || width > crop.Width || height > crop.Height ||
            (!aspect && (width == null || height == null))) throw Invalid();
        int ow = width ?? crop.Width, oh = height ?? crop.Height;
        if (aspect)
        {
            // Compare the two ratios before rounding. Never add padding.
            if ((long)ow * crop.Height <= (long)oh * crop.Width)
                oh = Math.Max(1, (int)(((long)ow * crop.Height + crop.Width / 2) / crop.Width));
            else
                ow = Math.Max(1, (int)(((long)oh * crop.Width + crop.Height / 2) / crop.Height));
        }
        bool jpeg = query["format"].FirstOrDefault() switch
        {
            null or "png" => false,
            "jpeg" => true,
            _ => throw Invalid()
        };
        int? quality = Number("quality");
        if (quality > 100 || (!jpeg && quality.HasValue)) throw Invalid();
        return new(monitor, crop, new Size(ow, oh), jpeg, quality ?? 85);
    }
}
