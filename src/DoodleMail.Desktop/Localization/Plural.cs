// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using DoodleMail.Desktop.Localization;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Selects complete sentences for nonnegative integer counts using CLDR cardinal categories.
	/// </summary>
	internal static class Plural
	{
		/// <summary>
		/// Gets the resource suffix for an integer count in the specified language.
		/// </summary>
		/// <param name="language">The two-letter language code of the translation.</param>
		/// <param name="count">The number of items.</param>
		/// <returns>The applicable CLDR cardinal category.</returns>
		internal static string Category (string language, int count)
		{
			int last = count % 10, pair = count % 100;

			switch (language) {
			case "ar":
				return count switch {
					0 => "Zero",
					1 => "One",
					2 => "Two",
					_ when pair is >= 3 and <= 10 => "Few",
					_ when pair >= 11 => "Many",
					_ => "Other"
				};
			case "pl":
			case "ru":
			case "uk":
				if (language == "pl" ? count == 1 : last == 1 && pair != 11)
					return "One";

				return last is >= 2 and <= 4 && pair is not (>= 12 and <= 14) ? "Few" : "Many";
			case "fr":
				if (count == 0)
					return "One";
				goto case "es";
			case "es":
			case "it":
				if (count > 0 && count % 1000000 == 0)
					return "Many";
				break;
			case "ja":
			case "ko":
			case "zh":
				return "Other";
			}

			return count == 1 ? "One" : "Other";
		}

		/// <summary>
		/// Formats a translated count, falling back to the parent language and then English.
		/// </summary>
		/// <remarks>
		/// Apply the rules of the translation, not the requested locale. For example, zero
		/// takes the singular in French but must still read "0 messages" in English.
		/// </remarks>
		/// <param name="otherKey">The name of the Counts resource ending in Other.</param>
		/// <param name="count">The item count, substituted at position zero.</param>
		/// <param name="first">Optional value for position one.</param>
		/// <param name="second">Optional value for position two.</param>
		/// <returns>The localized sentence with numbers formatted using the user's regional settings.</returns>
		internal static string Format (string otherKey, int count, object? first = null, object? second = null)
		{
			var manager = Counts.ResourceManager;
			var stem = otherKey.AsSpan (0, otherKey.Length - "Other".Length);

			for (var culture = CultureInfo.CurrentUICulture; ; culture = culture.Parent) {
				var resources = manager.GetResourceSet (culture, true, false);

				if (resources != null) {
					var suffix = Category (culture.TwoLetterISOLanguageName, count);
					var format = resources.GetString (string.Concat (stem, suffix)) ?? resources.GetString (otherKey);

					if (format != null)
						return string.Format (format, count, first, second);
				}

				if (culture.Equals (CultureInfo.InvariantCulture))
					throw new InvalidOperationException ($"Missing count resource: {otherKey}");
			}
		}
	}
}
