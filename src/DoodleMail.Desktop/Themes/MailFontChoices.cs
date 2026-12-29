// SPDX-License-Identifier: GPL-3.0-only

using System.Text.RegularExpressions;
using Avalonia.Media;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Provides installed font-family names for the mail font pickers.
	/// </summary>
	/// <remarks>
	/// The selectors share a distinct, culture-sorted list of family names; a preview fallback does not remove the original family from that list.
	/// </remarks>
	internal static class MailFontChoices
	{
		/// <summary>
		/// The installed family names captured when the picker list is first initialized, in display order.
		/// </summary>
		internal static readonly string[] Families = GetFamilies (FontManager.Current.SystemFonts.Select (font => font.Name));

		/// <summary>
		/// Filters malformed aliases without changing the installed names used to select a font.
		/// </summary>
		internal static string[] GetFamilies (IEnumerable<string> names)
		{
			return names.Where (name => !IsMalformedAlias (name)).Distinct ().Order (StringComparer.CurrentCultureIgnoreCase).ToArray ();
		}

		static bool IsMalformedAlias (string name)
		{
			// Some Bengali fonts expose literal Unicode escapes or UTF-8 read as Western text.
			// Bengali UTF-8 triples start with E0 A6 or E0 A7. Require a repeated sequence.
			return Regex.IsMatch (name, @"(?:\\u[0-9a-fA-F]{4}){2}|(?:\u00E0[\u00A6\u00A7].){2}");
		}
	}
}
