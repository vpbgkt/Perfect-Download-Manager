using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace PDM.App.Avalonia.Views;

/// <summary>Draws a QR code. Always dark on white, also in the dark theme, or many cameras cannot read it.</summary>
public sealed class QrCodeView : Control
{
    /// <summary>The code as rows of dark (true) and light modules, or null for nothing.</summary>
    public static readonly StyledProperty<IReadOnlyList<IReadOnlyList<bool>>?> CodeProperty =
        AvaloniaProperty.Register<QrCodeView, IReadOnlyList<IReadOnlyList<bool>>?>(nameof(Code));

    static QrCodeView()
    {
        AffectsRender<QrCodeView>(CodeProperty);
    }

    /// <inheritdoc cref="CodeProperty" />
    public IReadOnlyList<IReadOnlyList<bool>>? Code
    {
        get => GetValue(CodeProperty);
        set => SetValue(CodeProperty, value);
    }

    /// <inheritdoc />
    public override void Render(DrawingContext context)
    {
        if (Code is not { Count: > 0 } code)
        {
            return;
        }

        context.FillRectangle(Brushes.White, new Rect(Bounds.Size));

        // Whole screen pixels per module: blurred edges are what makes a small code hard to scan.
        double scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        double module = Math.Floor(Math.Min(Bounds.Width, Bounds.Height) * scale / code.Count) / scale;
        double left = Math.Round((Bounds.Width - module * code.Count) / 2 * scale) / scale;
        double top = Math.Round((Bounds.Height - module * code.Count) / 2 * scale) / scale;

        for (int y = 0; y < code.Count; y++)
        {
            for (int x = 0; x < code[y].Count; x++)
            {
                int start = x;
                while (x < code[y].Count && code[y][x])
                {
                    x++;
                }

                if (x > start)
                {
                    // One rectangle per run, so no light seams appear between neighbours.
                    context.FillRectangle(Brushes.Black,
                        new Rect(left + start * module, top + y * module, (x - start) * module, module));
                }
            }
        }
    }
}
