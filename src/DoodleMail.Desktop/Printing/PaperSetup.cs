// SPDX-License-Identifier: GPL-3.0-only

namespace DoodleMail.Desktop {
	/// <summary>
	/// The paper that the user has chosen in the print dialog of the system.
	/// </summary>
	/// <param name="Width">The width of the paper as it is printed, in units of 1/96 inch. For landscape, it is the longer side.</param>
	/// <param name="Height">The height of the paper as it is printed, in the same unit.</param>
	/// <param name="UnprintableMargin">The widest edge that the printer cannot print on, or zero if the system does not tell it.</param>
	internal sealed record PaperSetup (double Width, double Height, double UnprintableMargin = 0)
	{
		/// <summary>
		/// The number of millimeters in one inch.
		/// </summary>
		internal const double MillimetersPerInch = 25.4;

		/// <summary>
		/// The number of layout units in one inch.
		/// </summary>
		internal const double UnitsPerInch = 96;
	}
}
