// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using SkiaSharp;
using Std.Html.Controls.Resources;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Paints emoji with the bundled color font.
	/// </summary>
	/// <remarks>
	/// Linux may have no color font at all, and Windows 10 cannot draw the color format of this one.
	/// The font consists of several files. Each one contains whole sequences, so an emoji never needs two of them.
	/// The fonts stay in memory, and only the user interface thread may use them.
	/// </remarks>
	internal sealed class EmojiPainter
	{
		readonly List<ColorFont> fonts = [];

		EmojiPainter (string folder)
		{
			foreach (var file in Directory.GetFiles (folder, "noto-*.ttf").Order (StringComparer.Ordinal))
				fonts.Add (ColorFont.Load (File.ReadAllBytes (file)) ?? throw new InvalidDataException ("The emoji font is damaged."));

			if (fonts.Count == 0)
				throw new FileNotFoundException ("The emoji font is missing.");
		}

		/// <summary>
		/// Gets the painter for the whole application.
		/// </summary>
		/// <value>The painter, or null before the first call of <see cref="Load"/>.</value>
		internal static EmojiPainter? Shared { get; private set; }

		/// <summary>
		/// Loads the bundled font, unless it is already loaded.
		/// </summary>
		/// <param name="folder">The directory of the font files.</param>
		/// <returns>The painter for the whole application.</returns>
		/// <exception cref="IOException">
		/// The font is missing or could not be read.
		/// </exception>
		/// <exception cref="InvalidDataException">
		/// The font is damaged.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the font was denied.
		/// </exception>
		internal static EmojiPainter Load (string folder)
		{
			return Shared ??= new EmojiPainter (folder);
		}

		/// <summary>
		/// Paints an emoji on a transparent square.
		/// </summary>
		/// <param name="emoji">The complete Unicode sequence.</param>
		/// <param name="size">The width and height of the picture in pixels.</param>
		/// <returns>The picture, which the caller has to dispose, or null if the font does not contain the sequence.</returns>
		internal SKBitmap? Paint (string emoji, int size)
		{
			var bitmap = new SKBitmap (size, size, SKColorType.Bgra8888, SKAlphaType.Premul);

			foreach (var font in fonts) {
				if (font.Draw (emoji, size, bitmap.GetPixels (), bitmap.RowBytes))
					return bitmap;
			}

			bitmap.Dispose ();
			return null;
		}
	}
}
