// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Displays one emoji in color at the resolution of the screen.
	/// </summary>
	/// <remarks>
	/// The bundled font does not contain every sequence of the catalog. The system's font draws the others.
	/// </remarks>
	internal sealed class EmojiImage : Control
	{
		/// <summary>
		/// Identifies the <see cref="Glyph"/> property.
		/// </summary>
		public static readonly StyledProperty<string?> GlyphProperty =
			AvaloniaProperty.Register<EmojiImage, string?> (nameof (Glyph));

		Bitmap? picture;
		string? pictureGlyph;
		int pictureSize;

		static EmojiImage ()
		{
			AffectsRender<EmojiImage> (GlyphProperty);
		}

		/// <summary>
		/// Gets or sets the emoji to display.
		/// </summary>
		/// <value>The complete Unicode sequence, or null for an empty square.</value>
		public string? Glyph {
			get => GetValue (GlyphProperty);
			set => SetValue (GlyphProperty, value);
		}

		/// <summary>
		/// Draws the picture, and paints it before if the emoji, the size or the resolution has changed.
		/// </summary>
		/// <param name="context">The target of the drawing.</param>
		public override void Render (DrawingContext context)
		{
			double scaling = TopLevel.GetTopLevel (this)?.RenderScaling ?? 1;
			double side = Math.Min (Bounds.Width, Bounds.Height);
			int size = (int) Math.Round (side * scaling);

			if (Glyph is not { Length: > 0 } glyph || size <= 0)
				return;

			if (glyph != pictureGlyph || size != pictureSize) {
				picture?.Dispose ();
				picture = Paint (glyph, size, scaling);
				pictureGlyph = glyph;
				pictureSize = size;
			}

			if (picture != null) {
				context.DrawImage (picture, new Rect (picture.Size));
				return;
			}

			var text = new FormattedText (glyph, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface (TextElement.GetFontFamily (this)),
				side * 0.75, TextElement.GetForeground (this));

			context.DrawText (text, new Point ((Bounds.Width - text.Width) / 2, (Bounds.Height - text.Height) / 2));
		}

		/// <summary>
		/// Releases the picture when a list removes the control or uses it again.
		/// </summary>
		/// <param name="e">The visual tree that contained the control.</param>
		protected override void OnDetachedFromVisualTree (VisualTreeAttachmentEventArgs e)
		{
			base.OnDetachedFromVisualTree (e);
			picture?.Dispose ();
			picture = null;
			pictureGlyph = null;
		}

		static Bitmap? Paint (string glyph, int size, double scaling)
		{
			using var pixels = EmojiPainter.Shared?.Paint (glyph, size);

			return pixels == null ? null : new Bitmap (PixelFormats.Bgra8888, AlphaFormat.Premul, pixels.GetPixels (),
				new PixelSize (size, size), new Vector (96 * scaling, 96 * scaling), pixels.RowBytes);
		}
	}
}
