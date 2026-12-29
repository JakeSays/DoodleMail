// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Xml;
using System.Xml.Linq;
using SkiaSharp;
using Std.Html.Controls.Messages;
using Std.Html.Controls.Resources;
using Svg.Skia;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Converts pictures in formats that mail readers may not show to PNG.
	/// </summary>
	internal static class PictureConverter
	{
		const long MaxPixels = 40_000_000;
		const string TooLarge = "Pictures larger than 40 megapixels are not supported.";
		const string Unreadable = "This picture could not be decoded. Convert it to PNG or attach the original file.";

		/// <summary>
		/// How many pixels of the PNG correspond to one CSS pixel of an SVG drawing, so that it looks sharp on most screens.
		/// </summary>
		const float DrawingScale = 2;

		static readonly MessageLimits limits = new MessageLimits (maximumImagePixelCount: MaxPixels);

		/// <summary>
		/// Decodes a bitmap file and saves it as PNG.
		/// </summary>
		/// <remarks>
		/// The decoder is that of the message editor, which also reads AVIF files and turns photos upright.
		/// </remarks>
		/// <param name="source">The stream positioned at the start of the file. Only the first frame of an animation is used.</param>
		/// <param name="fileName">An optional path or file name, whose extension is replaced.</param>
		/// <returns>A new picture with the converted bytes.</returns>
		/// <exception cref="NotSupportedException">
		/// The file cannot be decoded or is too large.
		/// </exception>
		/// <exception cref="IOException">
		/// The source stream could not be read.
		/// </exception>
		internal static ComposerPicture ConvertBitmap (Stream source, string? fileName)
		{
			using var copy = new MemoryStream ();

			source.CopyTo (copy);

			var file = copy.GetBuffer ().AsSpan (0, (int) copy.Length);

			if (!IsAvif (file)) {
				copy.Position = 0;
				CheckBitmap (copy);
			}

			return Create (ImageConverter.ConvertToPng (file, limits) ?? throw new NotSupportedException (Unreadable), fileName);
		}

		/// <summary>
		/// Recognizes AVIF files, for which Skia has no decoder.
		/// </summary>
		/// <param name="start">At least the first twelve bytes of the file.</param>
		/// <returns>True for a single picture and for an animation.</returns>
		internal static bool IsAvif (ReadOnlySpan<byte> start)
		{
			return start.Length >= 12 && start[4..].StartsWith ("ftypavi"u8) && start[11] is (byte) 'f' or (byte) 's';
		}

		/// <summary>
		/// Checks that a bitmap file can be decoded and has at most 40 megapixels.
		/// </summary>
		/// <param name="source">The stream positioned at the start of the file.</param>
		/// <exception cref="NotSupportedException">
		/// The file cannot be decoded or is too large.
		/// </exception>
		internal static void CheckBitmap (Stream source)
		{
			OpenBitmap (source).Dispose ();
		}

		static SKCodec OpenBitmap (Stream source)
		{
			var codec = SKCodec.Create (source) ?? throw new NotSupportedException (Unreadable);

			if ((long) codec.Info.Width * codec.Info.Height <= MaxPixels)
				return codec;

			codec.Dispose ();
			throw new NotSupportedException (TooLarge);
		}

		/// <summary>
		/// Renders an SVG drawing as PNG, without anything that it refers to outside of the file.
		/// </summary>
		/// <param name="source">The stream positioned at the start of the file.</param>
		/// <param name="fileName">An optional path or file name, whose extension is replaced.</param>
		/// <returns>A new picture with the rendered drawing.</returns>
		/// <exception cref="NotSupportedException">
		/// The drawing cannot be read or is too large.
		/// </exception>
		internal static ComposerPicture ConvertDrawing (Stream source, string? fileName)
		{
			using var svg = new SKSvg ();

			svg.Settings.EnableJavaScript = false;
			svg.Settings.EnableExternalJavaScript = false;

			SKPicture? drawing;

			try {
				using var xml = XmlReader.Create (source, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null });
				var document = XDocument.Load (xml);

				foreach (var reference in document.Descendants ().Attributes ().Where (IsExternal).ToArray ())
					reference.Remove ();

				using var reader = document.CreateReader ();

				drawing = svg.Load (reader);
			} catch (XmlException ex) {
				throw new NotSupportedException (Unreadable, ex);
			}

			if (drawing == null || drawing.CullRect.IsEmpty)
				throw new NotSupportedException (Unreadable);

			var bounds = drawing.CullRect;
			var width = Math.Ceiling (bounds.Width * DrawingScale);
			var height = Math.Ceiling (bounds.Height * DrawingScale);

			if (width * height > MaxPixels)
				throw new NotSupportedException (TooLarge);

			using var bitmap = new SKBitmap ((int) width, (int) height);
			using var canvas = new SKCanvas (bitmap);

			canvas.Clear (SKColors.Transparent);
			canvas.Scale (DrawingScale);
			canvas.Translate (-bounds.Left, -bounds.Top);
			canvas.DrawPicture (drawing);

			using var png = bitmap.Encode (SKEncodedImageFormat.Png, 100);

			return Create (png.ToArray (), fileName);
		}

		static bool IsExternal (XAttribute attribute)
		{
			var value = attribute.Value.TrimStart ();

			return attribute.Name.LocalName is "href" or "src" && !value.StartsWith ('#') && !value.StartsWith ("data:", StringComparison.OrdinalIgnoreCase);
		}

		static ComposerPicture Create (byte[] png, string? fileName)
		{
			if (png.Length > ComposerPicture.MaxBytes)
				throw new NotSupportedException ("The converted PNG exceeds 20 MiB. Resize the picture or attach the original file.");

			return new ComposerPicture (Guid.NewGuid (), "png", png, Path.ChangeExtension (Path.GetFileName (fileName), ".png"));
		}
	}
}
