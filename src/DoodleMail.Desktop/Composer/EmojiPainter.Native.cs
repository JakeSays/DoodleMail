// SPDX-License-Identifier: GPL-3.0-only

using System.Runtime.InteropServices;

namespace DoodleMail.Desktop {
	internal sealed partial class EmojiPainter
	{
		const string HarfBuzz = "libHarfBuzzSharp";

		/// <summary>
		/// Describes one color of a gradient, like hb_color_stop_t.
		/// </summary>
		[StructLayout (LayoutKind.Sequential)]
		struct ColorStop
		{
			internal float Offset;
			internal int IsForeground;
			internal uint Color;
		}

		[UnmanagedFunctionPointer (CallingConvention.Cdecl)]
		delegate void DrawPointFunction (IntPtr functions, IntPtr data, IntPtr state, float x, float y, IntPtr userData);

		[UnmanagedFunctionPointer (CallingConvention.Cdecl)]
		delegate void DrawQuadraticFunction (IntPtr functions, IntPtr data, IntPtr state, float controlX, float controlY, float x, float y, IntPtr userData);

		[UnmanagedFunctionPointer (CallingConvention.Cdecl)]
		delegate void DrawCubicFunction (IntPtr functions, IntPtr data, IntPtr state, float firstX, float firstY, float secondX, float secondY, float x, float y, IntPtr userData);

		[UnmanagedFunctionPointer (CallingConvention.Cdecl)]
		delegate void DrawCloseFunction (IntPtr functions, IntPtr data, IntPtr state, IntPtr userData);

		[UnmanagedFunctionPointer (CallingConvention.Cdecl)]
		delegate void PaintFunction (IntPtr functions, IntPtr data, IntPtr userData);

		[UnmanagedFunctionPointer (CallingConvention.Cdecl)]
		delegate void PaintTransformFunction (IntPtr functions, IntPtr data, float scaleX, float skewY, float skewX, float scaleY, float x, float y, IntPtr userData);

		[UnmanagedFunctionPointer (CallingConvention.Cdecl)]
		delegate void PaintGlyphFunction (IntPtr functions, IntPtr data, uint glyph, IntPtr font, IntPtr userData);

		[UnmanagedFunctionPointer (CallingConvention.Cdecl)]
		delegate void PaintRectangleFunction (IntPtr functions, IntPtr data, float left, float bottom, float right, float top, IntPtr userData);

		[UnmanagedFunctionPointer (CallingConvention.Cdecl)]
		delegate void PaintColorFunction (IntPtr functions, IntPtr data, int isForeground, uint color, IntPtr userData);

		[UnmanagedFunctionPointer (CallingConvention.Cdecl)]
		delegate void PaintGradientFunction (IntPtr functions, IntPtr data, IntPtr colorLine, float first, float second, float third, float fourth, float fifth, float sixth, IntPtr userData);

		[UnmanagedFunctionPointer (CallingConvention.Cdecl)]
		delegate void PaintSweepFunction (IntPtr functions, IntPtr data, IntPtr colorLine, float x, float y, float start, float end, IntPtr userData);

		[UnmanagedFunctionPointer (CallingConvention.Cdecl)]
		delegate void PaintGroupFunction (IntPtr functions, IntPtr data, int mode, IntPtr userData);

		[DllImport (HarfBuzz, CallingConvention = CallingConvention.Cdecl)]
		static extern IntPtr hb_draw_funcs_create ();

		[DllImport (HarfBuzz, CallingConvention = CallingConvention.Cdecl)]
		static extern void hb_draw_funcs_set_move_to_func (IntPtr functions, DrawPointFunction function, IntPtr userData, IntPtr destroy);

		[DllImport (HarfBuzz, CallingConvention = CallingConvention.Cdecl)]
		static extern void hb_draw_funcs_set_line_to_func (IntPtr functions, DrawPointFunction function, IntPtr userData, IntPtr destroy);

		[DllImport (HarfBuzz, CallingConvention = CallingConvention.Cdecl)]
		static extern void hb_draw_funcs_set_quadratic_to_func (IntPtr functions, DrawQuadraticFunction function, IntPtr userData, IntPtr destroy);

		[DllImport (HarfBuzz, CallingConvention = CallingConvention.Cdecl)]
		static extern void hb_draw_funcs_set_cubic_to_func (IntPtr functions, DrawCubicFunction function, IntPtr userData, IntPtr destroy);

		[DllImport (HarfBuzz, CallingConvention = CallingConvention.Cdecl)]
		static extern void hb_draw_funcs_set_close_path_func (IntPtr functions, DrawCloseFunction function, IntPtr userData, IntPtr destroy);

		[DllImport (HarfBuzz, CallingConvention = CallingConvention.Cdecl)]
		static extern void hb_font_draw_glyph (IntPtr font, uint glyph, IntPtr functions, IntPtr data);

		[DllImport (HarfBuzz, CallingConvention = CallingConvention.Cdecl)]
		static extern IntPtr hb_paint_funcs_create ();

		[DllImport (HarfBuzz, CallingConvention = CallingConvention.Cdecl)]
		static extern void hb_paint_funcs_set_push_transform_func (IntPtr functions, PaintTransformFunction function, IntPtr userData, IntPtr destroy);

		[DllImport (HarfBuzz, CallingConvention = CallingConvention.Cdecl)]
		static extern void hb_paint_funcs_set_pop_transform_func (IntPtr functions, PaintFunction function, IntPtr userData, IntPtr destroy);

		[DllImport (HarfBuzz, CallingConvention = CallingConvention.Cdecl)]
		static extern void hb_paint_funcs_set_push_clip_glyph_func (IntPtr functions, PaintGlyphFunction function, IntPtr userData, IntPtr destroy);

		[DllImport (HarfBuzz, CallingConvention = CallingConvention.Cdecl)]
		static extern void hb_paint_funcs_set_push_clip_rectangle_func (IntPtr functions, PaintRectangleFunction function, IntPtr userData, IntPtr destroy);

		[DllImport (HarfBuzz, CallingConvention = CallingConvention.Cdecl)]
		static extern void hb_paint_funcs_set_pop_clip_func (IntPtr functions, PaintFunction function, IntPtr userData, IntPtr destroy);

		[DllImport (HarfBuzz, CallingConvention = CallingConvention.Cdecl)]
		static extern void hb_paint_funcs_set_color_func (IntPtr functions, PaintColorFunction function, IntPtr userData, IntPtr destroy);

		[DllImport (HarfBuzz, CallingConvention = CallingConvention.Cdecl)]
		static extern void hb_paint_funcs_set_linear_gradient_func (IntPtr functions, PaintGradientFunction function, IntPtr userData, IntPtr destroy);

		[DllImport (HarfBuzz, CallingConvention = CallingConvention.Cdecl)]
		static extern void hb_paint_funcs_set_radial_gradient_func (IntPtr functions, PaintGradientFunction function, IntPtr userData, IntPtr destroy);

		[DllImport (HarfBuzz, CallingConvention = CallingConvention.Cdecl)]
		static extern void hb_paint_funcs_set_sweep_gradient_func (IntPtr functions, PaintSweepFunction function, IntPtr userData, IntPtr destroy);

		[DllImport (HarfBuzz, CallingConvention = CallingConvention.Cdecl)]
		static extern void hb_paint_funcs_set_push_group_func (IntPtr functions, PaintFunction function, IntPtr userData, IntPtr destroy);

		[DllImport (HarfBuzz, CallingConvention = CallingConvention.Cdecl)]
		static extern void hb_paint_funcs_set_pop_group_func (IntPtr functions, PaintGroupFunction function, IntPtr userData, IntPtr destroy);

		[DllImport (HarfBuzz, CallingConvention = CallingConvention.Cdecl)]
		static extern void hb_font_paint_glyph (IntPtr font, uint glyph, IntPtr functions, IntPtr data, uint palette, uint foreground);

		[DllImport (HarfBuzz, CallingConvention = CallingConvention.Cdecl)]
		static extern uint hb_color_line_get_color_stops (IntPtr colorLine, uint start, ref uint count, [Out] ColorStop[] stops);

		[DllImport (HarfBuzz, CallingConvention = CallingConvention.Cdecl)]
		static extern int hb_color_line_get_extend (IntPtr colorLine);
	}
}
