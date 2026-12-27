// SPDX-License-Identifier: GPL-3.0-only

using MimeKit;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Keeps the original From, To and Cc lists so the reader can display names without losing mailbox identities or groups.
	/// </summary>
	/// <remarks>
	/// The lists are retained by reference.
	/// </remarks>
	/// <param name="From">Authors listed in the From header.</param>
	/// <param name="To">Primary recipients.</param>
	/// <param name="Cc">Carbon-copy recipients.</param>
	internal sealed record HeaderAddresses (InternetAddressList From, InternetAddressList To, InternetAddressList Cc)
	{
		/// <summary>
		/// Yields mailbox labels interleaved with non-interactive separators and group labels.
		/// </summary>
		/// <param name="list">Addresses from a single header or group.</param>
		/// <returns>Display text in header order, paired with a mailbox only for clickable labels.</returns>
		internal static IEnumerable<(string Text, MailboxAddress? Mailbox)> Parts (InternetAddressList list)
		{
			for (int i = 0; i < list.Count; i++) {
				if (i > 0)
					yield return (", ", null);

				if (list[i] is MailboxAddress mailbox) {
					yield return (string.IsNullOrWhiteSpace (mailbox.Name) ? mailbox.Address : mailbox.Name, mailbox);
				} else if (list[i] is GroupAddress group) {
					yield return (group.Name + (group.Members.Count > 0 ? ": " : ":"), null);

					foreach (var part in Parts (group.Members))
						yield return part;

					yield return (";", null);
				}
			}
		}
	}
}
