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

		/// <summary>
		/// Normalizes an exact image host or a leading wildcard below a registrable domain.
		/// </summary>
		internal static string? ParsePermission (string input)
		{
			var text = input.Trim ();

			if (!text.StartsWith ("*.", StringComparison.Ordinal))
				return RemoteImageDownload.ParseHost (text);

			var suffix = text[2..];

			if (suffix != suffix.Trim () || RemoteImageDownload.ParseHost (suffix) is not { } host || host.EndsWith ('.'))
				return null;

			return RegistrableDomain (host) != null ? "*." + host : null;
		}

		static IEnumerable<string> Wildcards (string host)
		{
			if (RegistrableDomain (host) is not { } domain)
				yield break;

			var name = host.TrimEnd ('.');

			while (name.Length > domain.Length) {
				name = name[(name.IndexOf ('.') + 1)..];
				yield return "*." + name;
			}
		}

		/// <summary>
		/// Checks a normalized host against exact and subdomain-only permissions on DNS label boundaries.
		/// </summary>
		internal static bool IsTrusted (IReadOnlySet<string> trusted, string host)
		{
			return trusted.Contains (host) || (trusted.Count != 0 && Wildcards (host).Any (trusted.Contains));
		}

		/// <summary>
		/// Lists the permissions the current message can toggle, without offering redundant grants
		/// for hosts already covered by a wildcard.
		/// </summary>
		internal static IEnumerable<string> PermissionOptions (IEnumerable<Uri> images, IReadOnlySet<string> trusted)
		{
			var exact = new SortedSet<string> (StringComparer.OrdinalIgnoreCase);
			var patterns = new SortedSet<string> (StringComparer.OrdinalIgnoreCase);

			foreach (var host in images.Select (uri => uri.IdnHost).Distinct (StringComparer.OrdinalIgnoreCase)) {
				string? broadest = null;
				bool covered = false;

				foreach (var wildcard in Wildcards (host)) {
					broadest = wildcard;

					if (trusted.Contains (wildcard)) {
						patterns.Add (wildcard);
						covered = true;
					}
				}

				if (!covered || trusted.Contains (host))
					exact.Add (host);

				if (!covered && broadest != null)
					patterns.Add (broadest);
			}

			return exact.Concat (patterns);
		}
	}
}
