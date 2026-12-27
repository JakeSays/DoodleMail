// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Shares bundled provider logos across settings pages.
	/// </summary>
	internal static class ProviderLogos
	{
		static readonly Dictionary<string, Bitmap> logos = [];

		/// <summary>
		/// Gets a shared bitmap by resource name without the PNG extension.
		/// </summary>
		/// <remarks>
		/// Call on the UI thread. The cache owns the bitmap for the lifetime of the application.
		/// </remarks>
		internal static Bitmap Get (string name)
		{
			if (!logos.TryGetValue (name, out var logo)) {
				using var stream = AssetLoader.Open (new Uri ($"avares://DoodleMail.Desktop/Assets/Providers/{name}.png"));

				logo = new Bitmap (stream);
				logos[name] = logo;
			}

			return logo;
		}
	}
}
