// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using HyperText.Painting.Printing;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Lists the paper sizes of the print window with the names that other programs use for them.
	/// </summary>
	internal static class PaperNames
	{
		/// <summary>
		/// The sizes in the order of the print window.
		/// </summary>
		internal static readonly (PaperSize Size, string Label, string StandardName, short WindowsNumber)[] All = [
			(PaperSize.Letter, "Letter", "na_letter_8.5x11in", 1),
			(PaperSize.Legal, "Legal", "na_legal_8.5x14in", 5),
			(PaperSize.Tabloid, "Tabloid", "na_ledger_11x17in", 3),
			(PaperSize.A3, "A3", "iso_a3_297x420mm", 8),
			(PaperSize.A4, "A4", "iso_a4_210x297mm", 9),
			(PaperSize.A5, "A5", "iso_a5_148x210mm", 11)
		];

		/// <summary>
		/// Finds the entry with a size.
		/// </summary>
		/// <param name="size">The size of the upright sheet.</param>
		/// <returns>The position in <see cref="All"/>, or -1 for another size.</returns>
		internal static int IndexOf (PaperSize size)
		{
			return Array.FindIndex (All, entry => Math.Abs (entry.Size.Width - size.Width) < 1 && Math.Abs (entry.Size.Height - size.Height) < 1);
		}

		/// <summary>
		/// Finds the name from the standard PWG 5101.1, which CUPS and the desktop use.
		/// </summary>
		/// <param name="size">The size of the upright sheet.</param>
		/// <returns>The standard name and the label for the user.</returns>
		internal static (string StandardName, string Label) Find (PaperSize size)
		{
			int index = IndexOf (size);

			if (index >= 0)
				return (All[index].StandardName, All[index].Label);

			const double millimeters = PaperSetup.MillimetersPerInch / PaperSetup.UnitsPerInch;
			var dimensions = string.Create (CultureInfo.InvariantCulture, $"{size.Width * millimeters:0.##}x{size.Height * millimeters:0.##}mm");

			return ("custom_" + dimensions + "_" + dimensions, dimensions);
		}
	}
}
