// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Runtime.InteropServices;
using HarfBuzzSharp;
using SkiaSharp;
using Buffer = HarfBuzzSharp.Buffer;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Paints emoji with the bundled color font.
	/// </summary>
	/// <remarks>
	/// HarfBuzz reads the font, because Skia needs Windows 11 for its color format, and Linux may have no color font at all.
	/// The font consists of several files. Each one contains whole sequences, so an emoji never needs two of them.
	/// The fonts stay in memory, and only the user interface thread may use them.
	/// </remarks>
	internal sealed partial class EmojiPainter
	{
		const uint OpaqueBlack = 0xFF;
		static readonly SKRect unlimited = new SKRect (-100000, -100000, 100000, 100000);

		// The fonts use the memory of these arrays.
		readonly List<byte[]> files = [];
		readonly List<Font> fonts = [];
		readonly Stack<(SKPictureRecorder Recorder, SKCanvas Parent)> groups = [];
		readonly IntPtr drawFunctions = hb_draw_funcs_create ();
		readonly IntPtr paintFunctions = hb_paint_funcs_create ();

		// HarfBuzz keeps the addresses of these functions, so they must stay alive.
		readonly Delegate[] callbacks;

		SKCanvas canvas = null!;
		SKPath outline = null!;

		EmojiPainter (string folder)
		{
			foreach (var file in Directory.GetFiles (folder, "noto-*.ttf").Order (StringComparer.Ordinal)) {
				using var stream = File.OpenRead (file);
				var data = GC.AllocateUninitializedArray<byte> ((int) stream.Length, pinned: true);

				stream.ReadExactly (data);

				using var blob = new Blob (Marshal.UnsafeAddrOfPinnedArrayElement (data, 0), data.Length, MemoryMode.ReadOnly);
				using var face = new Face (blob, 0);

				files.Add (data);
				fonts.Add (new Font (face));
			}

			if (fonts.Count == 0)
				throw new FileNotFoundException ("The emoji font is missing.");

			var moveTo = new DrawPointFunction ((_, _, _, x, y, _) => outline.MoveTo (x, y));
			var lineTo = new DrawPointFunction ((_, _, _, x, y, _) => outline.LineTo (x, y));
			var quadraticTo = new DrawQuadraticFunction ((_, _, _, controlX, controlY, x, y, _) => outline.QuadTo (controlX, controlY, x, y));
			var cubicTo = new DrawCubicFunction ((_, _, _, firstX, firstY, secondX, secondY, x, y, _) => outline.CubicTo (firstX, firstY, secondX, secondY, x, y));
			var closePath = new DrawCloseFunction ((_, _, _, _) => outline.Close ());
			var pushTransform = new PaintTransformFunction (PushTransform);
			var pushClipGlyph = new PaintGlyphFunction (PushClipGlyph);
			var pushClipRectangle = new PaintRectangleFunction (PushClipRectangle);
			var restore = new PaintFunction ((_, _, _) => canvas.Restore ());
			var paintColor = new PaintColorFunction ((_, _, _, color, _) => canvas.DrawColor (ToColor (color), SKBlendMode.SrcOver));
			var paintLinearGradient = new PaintGradientFunction (PaintLinearGradient);
			var paintRadialGradient = new PaintGradientFunction (PaintRadialGradient);
			var paintSweepGradient = new PaintSweepFunction (PaintSweepGradient);
			var pushGroup = new PaintFunction (PushGroup);
			var popGroup = new PaintGroupFunction (PopGroup);

			callbacks = [moveTo, lineTo, quadraticTo, cubicTo, closePath, pushTransform, pushClipGlyph, pushClipRectangle, restore, paintColor,
				paintLinearGradient, paintRadialGradient, paintSweepGradient, pushGroup, popGroup];

			hb_draw_funcs_set_move_to_func (drawFunctions, moveTo, IntPtr.Zero, IntPtr.Zero);
			hb_draw_funcs_set_line_to_func (drawFunctions, lineTo, IntPtr.Zero, IntPtr.Zero);
			hb_draw_funcs_set_quadratic_to_func (drawFunctions, quadraticTo, IntPtr.Zero, IntPtr.Zero);
			hb_draw_funcs_set_cubic_to_func (drawFunctions, cubicTo, IntPtr.Zero, IntPtr.Zero);
			hb_draw_funcs_set_close_path_func (drawFunctions, closePath, IntPtr.Zero, IntPtr.Zero);
			hb_paint_funcs_set_push_transform_func (paintFunctions, pushTransform, IntPtr.Zero, IntPtr.Zero);
			hb_paint_funcs_set_pop_transform_func (paintFunctions, restore, IntPtr.Zero, IntPtr.Zero);
			hb_paint_funcs_set_push_clip_glyph_func (paintFunctions, pushClipGlyph, IntPtr.Zero, IntPtr.Zero);
			hb_paint_funcs_set_push_clip_rectangle_func (paintFunctions, pushClipRectangle, IntPtr.Zero, IntPtr.Zero);
			hb_paint_funcs_set_pop_clip_func (paintFunctions, restore, IntPtr.Zero, IntPtr.Zero);
			hb_paint_funcs_set_color_func (paintFunctions, paintColor, IntPtr.Zero, IntPtr.Zero);
			hb_paint_funcs_set_linear_gradient_func (paintFunctions, paintLinearGradient, IntPtr.Zero, IntPtr.Zero);
			hb_paint_funcs_set_radial_gradient_func (paintFunctions, paintRadialGradient, IntPtr.Zero, IntPtr.Zero);
			hb_paint_funcs_set_sweep_gradient_func (paintFunctions, paintSweepGradient, IntPtr.Zero, IntPtr.Zero);
			hb_paint_funcs_set_push_group_func (paintFunctions, pushGroup, IntPtr.Zero, IntPtr.Zero);
			hb_paint_funcs_set_pop_group_func (paintFunctions, popGroup, IntPtr.Zero, IntPtr.Zero);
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
			foreach (var font in fonts) {
				if (FindGlyph (font, emoji) is not { } glyph)
					continue;

				var bitmap = new SKBitmap (size, size, SKColorType.Bgra8888, SKAlphaType.Premul);

				using (canvas = new SKCanvas (bitmap)) {
					float scale = size / (float) font.GetHorizontalGlyphAdvance (glyph);

					font.TryGetHorizontalFontExtents (out var extents);
					canvas.Clear (SKColors.Transparent);

					// The vertical axis of a font points upward.
					canvas.Translate (0, (size + (extents.Ascender + extents.Descender) * scale) / 2);
					canvas.Scale (scale, -scale);
					hb_font_paint_glyph (font.Handle, glyph, paintFunctions, IntPtr.Zero, 0, OpaqueBlack);
				}

				return bitmap;
			}

			return null;
		}

		/// <summary>
		/// Finds the single glyph for a sequence.
		/// </summary>
		/// <returns>The number of the glyph, or null if the font only contains parts of the sequence.</returns>
		static uint? FindGlyph (Font font, string emoji)
		{
			if (!font.TryGetNominalGlyph (char.ConvertToUtf32 (emoji, 0), out _))
				return null;

			using var buffer = new Buffer { Flags = BufferFlags.RemoveDefaultIgnorables };

			buffer.AddUtf16 (emoji);
			buffer.GuessSegmentProperties ();
			font.Shape (buffer);

			return buffer.GlyphInfos is [{ Codepoint: not 0 } glyph] ? glyph.Codepoint : null;
		}

		static SKColor ToColor (uint color)
		{
			// The bytes are blue, green, red and alpha, from the highest to the lowest.
			return new SKColor ((byte) (color >> 8), (byte) (color >> 16), (byte) (color >> 24), (byte) color);
		}

		void PushTransform (IntPtr functions, IntPtr data, float scaleX, float skewY, float skewX, float scaleY, float x, float y, IntPtr userData)
		{
			canvas.Save ();
			canvas.Concat (new SKMatrix (scaleX, skewX, x, skewY, scaleY, y, 0, 0, 1));
		}

		void PushClipGlyph (IntPtr functions, IntPtr data, uint glyph, IntPtr font, IntPtr userData)
		{
			using var path = new SKPath ();

			outline = path;
			hb_font_draw_glyph (font, glyph, drawFunctions, IntPtr.Zero);
			canvas.Save ();
			canvas.ClipPath (path, SKClipOperation.Intersect, true);
		}

		void PushClipRectangle (IntPtr functions, IntPtr data, float left, float bottom, float right, float top, IntPtr userData)
		{
			canvas.Save ();
			canvas.ClipRect (new SKRect (left, bottom, right, top), SKClipOperation.Intersect, true);
		}

		void PushGroup (IntPtr functions, IntPtr data, IntPtr userData)
		{
			// Skia needs the blend mode at the start of a layer, but HarfBuzz reports it at the end.
			var recorder = new SKPictureRecorder ();

			groups.Push ((recorder, canvas));
			canvas = recorder.BeginRecording (unlimited);
		}

		void PopGroup (IntPtr functions, IntPtr data, int mode, IntPtr userData)
		{
			var (recorder, parent) = groups.Pop ();

			using (recorder) {
				using var picture = recorder.EndRecording ();
				using var paint = new SKPaint ();

				// Skia has the additional mode Modulate before Screen. All other modes have the same order.
				paint.BlendMode = mode < (int) SKBlendMode.Modulate ? (SKBlendMode) mode : (SKBlendMode) (mode + 1);
				canvas = parent;
				canvas.DrawPicture (picture, paint);
			}
		}

		void PaintLinearGradient (IntPtr functions, IntPtr data, IntPtr colorLine, float x0, float y0, float x1, float y1, float x2, float y2, IntPtr userData)
		{
			var (colors, offsets, first, last) = ReadColors (colorLine);
			var start = new SKPoint (x0, y0);
			var direction = new SKPoint (x1 - x0, y1 - y0);
			var side = new SKPoint (x2 - x0, y2 - y0);
			float square = side.X * side.X + side.Y * side.Y;

			// The colors change at a right angle to the line between the first and the third point.
			if (square > 0) {
				float part = (direction.X * side.X + direction.Y * side.Y) / square;

				direction = new SKPoint (direction.X - part * side.X, direction.Y - part * side.Y);
			}

			PaintShader (SKShader.CreateLinearGradient (start + Multiply (direction, first), start + Multiply (direction, last), colors, offsets, ReadTileMode (colorLine)));
		}

		void PaintRadialGradient (IntPtr functions, IntPtr data, IntPtr colorLine, float x0, float y0, float radius0, float x1, float y1, float radius1, IntPtr userData)
		{
			var (colors, offsets, first, last) = ReadColors (colorLine);
			var start = new SKPoint (x0, y0);
			var direction = new SKPoint (x1 - x0, y1 - y0);
			float growth = radius1 - radius0;

			PaintShader (SKShader.CreateTwoPointConicalGradient (start + Multiply (direction, first), Math.Max (0, radius0 + growth * first),
				start + Multiply (direction, last), Math.Max (0, radius0 + growth * last), colors, offsets, ReadTileMode (colorLine)));
		}

		void PaintSweepGradient (IntPtr functions, IntPtr data, IntPtr colorLine, float x, float y, float start, float end, IntPtr userData)
		{
			var (colors, offsets, first, last) = ReadColors (colorLine);
			float startDegrees = float.RadiansToDegrees (start + (end - start) * first);
			float endDegrees = float.RadiansToDegrees (start + (end - start) * last);

			PaintShader (SKShader.CreateSweepGradient (new SKPoint (x, y), colors, offsets, ReadTileMode (colorLine), startDegrees, endDegrees));
		}

		void PaintShader (SKShader? shader)
		{
			// Skia has no shader for gradients of no length.
			if (shader == null)
				return;

			using (shader) {
				using var paint = new SKPaint { Shader = shader, IsDither = true };

				canvas.DrawPaint (paint);
			}
		}

		static SKPoint Multiply (SKPoint point, float factor)
		{
			return new SKPoint (point.X * factor, point.Y * factor);
		}

		static SKShaderTileMode ReadTileMode (IntPtr colorLine)
		{
			return hb_color_line_get_extend (colorLine) switch {
				1 => SKShaderTileMode.Repeat,
				2 => SKShaderTileMode.Mirror,
				_ => SKShaderTileMode.Clamp
			};
		}

		/// <summary>
		/// Reads the colors of a gradient.
		/// </summary>
		/// <remarks>
		/// The offsets of a font can start and end anywhere. Skia needs them between zero and one, so the caller moves the ends of the gradient.
		/// </remarks>
		/// <returns>The colors, their offsets between the first and the last one, and the original offsets of these two.</returns>
		static (SKColor[] Colors, float[] Offsets, float First, float Last) ReadColors (IntPtr colorLine)
		{
			uint count = 0;
			var stops = new ColorStop[hb_color_line_get_color_stops (colorLine, 0, ref count, [])];

			count = (uint) stops.Length;
			hb_color_line_get_color_stops (colorLine, 0, ref count, stops);

			var sorted = stops.OrderBy (stop => stop.Offset).ToArray ();
			float first = sorted[0].Offset, last = sorted[^1].Offset, length = last - first;

			return (Array.ConvertAll (sorted, stop => ToColor (stop.Color)), Array.ConvertAll (sorted, stop => length > 0 ? (stop.Offset - first) / length : 0), first, last);
		}
	}
}
