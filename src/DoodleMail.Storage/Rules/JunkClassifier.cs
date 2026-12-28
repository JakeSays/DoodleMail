// SPDX-License-Identifier: GPL-3.0-only

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using MimeKit;

namespace DoodleMail.Storage {
	/// <summary>
	/// Identifies the outcome of an enabled junk filter.
	/// </summary>
	public enum JunkClassification
	{
		/// <summary>
		/// There is insufficient evidence for a confident decision.
		/// </summary>
		Unknown,

		/// <summary>
		/// The sender is trusted or the message resembles legitimate mail.
		/// </summary>
		NotJunk,

		/// <summary>
		/// The sender is blocked or the message resembles junk.
		/// </summary>
		Junk
	}

	/// <summary>
	/// Reports a classification without filing the message or updating the training data.
	/// </summary>
	/// <param name="Classification">The decision from sender policy or the local model.</param>
	/// <param name="Probability">Estimated junk probability from zero to one, or null for sender overrides and insufficient evidence.</param>
	public sealed record JunkVerdict (JunkClassification Classification, double? Probability);

	/// <summary>
	/// Configures delivery for one POP3 account. All accounts share the archive's training data.
	/// </summary>
	public sealed record JunkSettings
	{
		/// <summary>
		/// Gets whether to classify incoming mail for this account.
		/// </summary>
		public bool Enabled { get; init; }

		/// <summary>
		/// Gets whether ordinary rules may override the initial Junk Mail destination.
		/// </summary>
		public bool RunRulesOnJunk { get; init; }

		/// <summary>
		/// Gets exact author addresses that bypass Bayesian classification as legitimate mail.
		/// </summary>
		public string[] Trusted { get; init; } = [];

		/// <summary>
		/// Gets exact author addresses classified as junk without consulting the model.
		/// </summary>
		public string[] Blocked { get; init; } = [];
	}

	/// <summary>
	/// Scores distinct words against a snapshot of explicit feedback from the local archive.
	/// </summary>
	internal sealed class JunkClassifier
	{
		const int MaxTokens = 512;
		readonly Dictionary<long, double> evidence = [];
		readonly int junk, good;

		/// <summary>
		/// Initializes the class sizes for smoothed document frequencies with equal prior odds.
		/// </summary>
		internal JunkClassifier (int junk, int good)
		{
			this.junk = junk;
			this.good = good;
		}

		/// <summary>
		/// Loads one recurring token's log likelihood ratio, ignoring weak clues.
		/// </summary>
		internal void AddToken (long token, int junkCount, int goodCount)
		{
			// Smooth at the same scale so a larger training set can't reverse a one-sided clue.
			var prior = 0.5 / Math.Min (junk, good);
			var spam = (double) junkCount / junk + prior;
			var legitimate = (double) goodCount / good + prior;
			var weight = Math.Log (spam / legitimate);

			if (Math.Abs (weight) >= Math.Log (1.5))
				evidence.Add (token, weight);
		}

		/// <summary>
		/// Classifies a borrowed message without changing it. Only one unambiguous From mailbox
		/// can override the model; display names and sender-supplied spam headers are not verdicts.
		/// </summary>
		internal JunkVerdict Classify (MimeMessage message, JunkSettings settings, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested ();

			if (message.From.Count == 1 && message.From[0] is MailboxAddress author && message.Headers.Count (h => h.Id == HeaderId.From) == 1) {
				if (settings.Blocked.Contains (author.Address, StringComparer.OrdinalIgnoreCase))
					return new JunkVerdict (JunkClassification.Junk, null);

				if (settings.Trusted.Contains (author.Address, StringComparer.OrdinalIgnoreCase))
					return new JunkVerdict (JunkClassification.NotJunk, null);
			}

			if (junk < 3 || good < 3 || evidence.Count < 3)
				return new JunkVerdict (JunkClassification.Unknown, null);

			var clues = Tokens (message, cancellationToken).Where (evidence.ContainsKey).Select (token => evidence[token])
				.OrderByDescending (weight => Math.Abs (weight)).Take (15).ToArray ();

			if (clues.Length < 3)
				return new JunkVerdict (JunkClassification.Unknown, null);

			var probability = 1 / (1 + Math.Exp (-clues.Sum ()));
			var classification = probability >= 0.99 ? JunkClassification.Junk :
				probability <= 0.01 ? JunkClassification.NotJunk : JunkClassification.Unknown;

			return new JunkVerdict (classification, probability);
		}

		/// <summary>
		/// Extracts the same bounded set of token fingerprints for scoring and feedback.
		/// The caller keeps the message and its backing stream open. Attachments are excluded.
		/// </summary>
		internal static HashSet<long> Tokens (MimeMessage message, CancellationToken cancellationToken)
		{
			var tokens = new HashSet<long> ();

			AddWords (tokens, message.Subject ?? string.Empty, cancellationToken);

			foreach (var part in LocalStore.SearchableBodyParts (message, cancellationToken)) {
				if (tokens.Count >= MaxTokens)
					break;

				AddWords (tokens, FieldSearchQuery.BodyText (part), cancellationToken);
			}

			return tokens;
		}

		static void AddWords (HashSet<long> tokens, string text, CancellationToken cancellationToken)
		{
			foreach (var (start, length) in FieldSearchQuery.Tokenize (text)) {
				cancellationToken.ThrowIfCancellationRequested ();

				if (length is < 3 or > 40)
					continue;

				var word = text.Substring (start, length).Normalize ().ToUpperInvariant ();
				var digest = SHA256.HashData (Encoding.UTF8.GetBytes (word));

				tokens.Add (BinaryPrimitives.ReadInt64LittleEndian (digest));

				if (tokens.Count == MaxTokens)
					break;
			}
		}
	}
}
