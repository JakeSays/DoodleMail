// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.Frozen;
using System.Globalization;
using System.IO;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Resolves image hosts against the bundled Public Suffix List, including private hosting services.
	/// </summary>
	internal static class ImageDomains
	{
		static readonly FrozenSet<string> rules = ReadRules ();

		static FrozenSet<string> ReadRules ()
		{
			using var stream = typeof (ImageDomains).Assembly.GetManifestResourceStream ("public_suffix_list.dat")
				?? throw new InvalidOperationException ("The bundled Public Suffix List is missing.");
			using var reader = new StreamReader (stream);
			var idn = new IdnMapping ();
			var names = new HashSet<string> (StringComparer.OrdinalIgnoreCase);

			while (reader.ReadLine () is { } line) {
				if (line.Length == 0 || line.StartsWith ("//", StringComparison.Ordinal))
					continue;

				int prefix = line.StartsWith ("*.", StringComparison.Ordinal) ? 2 : line[0] == '!' ? 1 : 0;

				names.Add (line[..prefix] + idn.GetAscii (line[prefix..]));
			}

			return names.ToFrozenSet (StringComparer.OrdinalIgnoreCase);
		}

		/// <summary>
		/// Gets the registrable domain of an ASCII DNS host, or null for a public suffix itself.
		/// </summary>
		/// <remarks>
		/// Match the longest rule first. An exception makes its leftmost label registrable;
		/// an unlisted top-level domain is itself a suffix.
		/// </remarks>
		internal static string? RegistrableDomain (string host)
		{
			string? previous = null;
			var name = host.TrimEnd ('.');

			while (true) {
				int dot = name.IndexOf ('.');

				if (dot < 0)
					return previous;

				if (rules.Contains ("!" + name))
					return name;

				if (rules.Contains (name) || rules.Contains ("*" + name[dot..]))
					return previous;

				previous = name;
				name = name[(dot + 1)..];
			}
		}
	}
}
