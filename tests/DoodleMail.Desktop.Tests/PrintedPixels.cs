// SPDX-License-Identifier: GPL-3.0-only

using System.Drawing;
using System.Runtime.InteropServices;
using HyperText.Painting.Printing;

namespace DoodleMail.Desktop.Tests {
	/// <summary>
	/// Reads the colors of a printed page.
	/// </summary>
	static class PrintedPixels
	{
		/// <summary>
		/// Counts the matching pixels in each row of a page, with one pixel for each layout unit.
		/// </summary>
		/// <param name="pages">The printed message.</param>
		/// <param name="page">The number of the page, starting at 0.</param>
		/// <param name="matches">Checks the red, green and blue part of a pixel.</param>
		/// <returns>The number of matching pixels from the first to the last row.</returns>
		internal static int[] CountByRow (PaginatedDocument pages, int page, Func<byte, byte, byte, bool> matches)
		{
			int width = (int) pages.PageSizes[page].Width, height = (int) pages.PageSizes[page].Height;
			var pixels = GC.AllocateUninitializedArray<byte> (width * height * 4, pinned: true);
			var counts = new int[height];

			pages.DrawPage (page, new Rectangle (0, 0, width, height), 96, Marshal.UnsafeAddrOfPinnedArrayElement (pixels, 0), width * 4);

			for (int i = 0; i < pixels.Length; i += 4) {
				if (matches (pixels[i + 2], pixels[i + 1], pixels[i]))
					counts[i / 4 / width]++;
			}

			return counts;
		}
	}
}
