// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using DoodleMail.Storage;
using MailKit;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Binds a numbered passage to its original folder membership and search filters.
	/// Only the passage and its number leave the desktop.
	/// </summary>
	internal sealed record ScoutSource (SearchHit Hit, string Passage, FolderQuery Query);

	/// <summary>
	/// Describes the local filters, ranking inputs and cumulative message count for one search.
	/// Semantic queries include the context variants actually passed to the encoder.
	/// </summary>
	internal readonly record struct ScoutSearchProgress (string Filters, string[] Keywords, IReadOnlyList<string> SemanticQueries,
		int FolderCount, int Examined);

	/// <summary>
	/// Finds evidence in cached bodies without consulting a mail server or changing the message list.
	/// </summary>
	internal sealed class ScoutSearch
	{
		const int MaxSources = 5;
		const int PassageLength = ScoutMail.MaxText / MaxSources;
		static readonly HashSet<string> stopWords = new HashSet<string> (StringComparer.OrdinalIgnoreCase) {
			"a", "about", "an", "and", "are", "at", "can", "could", "did", "do", "does", "email", "emails", "find",
			"for", "from", "has", "have", "how", "i", "in", "is", "it", "mail", "me", "message", "messages", "much",
			"my", "of", "on", "or", "our", "please", "say", "show", "tell", "that", "the", "this", "to", "was",
			"we", "were", "what", "when", "where", "which", "who", "why", "will", "with", "you"
		};
		readonly Func<Location, IFolderSource> source;
		readonly LocalStore archive;

		/// <summary>
		/// Gets the optional recipient of local query details and counts across all eligible folders.
		/// </summary>
		internal IProgress<ScoutSearchProgress>? Progress { get; init; }

		/// <summary>
		/// Borrows the archive and folder adapters for the duration of a queued cache read.
		/// </summary>
		internal ScoutSearch (LocalStore archive, Func<Location, IFolderSource> source)
		{
			this.archive = archive;
			this.source = source;
		}

		static IEnumerable<string> Windows (string text, CancellationToken cancellationToken)
		{
			for (int start = 0; start < text.Length;) {
				cancellationToken.ThrowIfCancellationRequested ();

				int end = Math.Min (start + PassageLength, text.Length);

				if (end < text.Length && char.IsLowSurrogate (text[end]))
					end--;

				yield return text[start..end].Trim ();

				if (end == text.Length)
					yield break;

				start = end - 96;
				if (char.IsLowSurrogate (text[start]))
					start++;
			}
		}

		static string Normalize (string text)
		{
			return string.Join (' ', text.Split ((char[]?) null, StringSplitOptions.RemoveEmptyEntries));
		}

		/// <summary>
		/// Ranks only body passages, keeping a bounded shortlist across all eligible folders.
		/// </summary>
		/// <remarks>
		/// Run on a worker thread. The caller owns the optional encoder. Reuse enabled body
		/// indexes by text digest, never by message position. Reopen shortlisted originals
		/// so a hidden alternative, stale cache entry or encrypted body cannot become evidence.
		/// </remarks>
		internal async Task<ScoutSource[]> FindAsync (string question, (Location Target, string Path)[] folders,
			ISemanticEncoder? encoder, CancellationToken cancellationToken)
		{
			var description = question.Trim ().TrimEnd ('?').TrimEnd ();

			cancellationToken.ThrowIfCancellationRequested ();

			if (description.Length == 0)
				return [];

			var query = FolderQuery.ByMeaning (description, MailSortField.Date, true, FolderFilter.All, Preferences.User.SearchSyntax);
			if (query.Natural is not { Topic.Length: > 0 } natural)
				return [];

			var topic = natural.Topic;
			var terms = Regex.Matches (topic, @"[\p{L}\p{N}]+").Select (match => match.Value)
				.Where (word => !stopWords.Contains (word)).Distinct (StringComparer.OrdinalIgnoreCase).Take (32).ToArray ();

			if (terms.Length == 0)
				return [];

			var queries = new List<string> ();
			var prompt = encoder == null ? null : new SemanticPrompt (topic, text => {
				queries.Add (text);
				return encoder.EncodeQuery (text);
			}, cancellationToken, encoder.Profile);
			var progress = new ScoutSearchProgress (query.Text, terms, queries, folders.Length, 0);
			var best = new List<(ScoutSource Source, float Score)> ();

			Progress?.Report (progress);

			foreach (var (target, path) in folders) {
				cancellationToken.ThrowIfCancellationRequested ();

				FolderResult result;

				try {
					result = await source (target).QueryCachedAsync (query, cancellationToken).ConfigureAwait (false);
				} catch (Exception ex) when (ex is FolderNotFoundException or KeyNotFoundException or FileNotFoundException) {
					Trace.TraceWarning ("Scout folder unavailable ({0}).", ex.GetType ().Name);
					continue;
				}

				var index = encoder == null ? null : SemanticIndex.ForAccount (target.Account?.Id, encoder.Profile);
				var passages = index?.Storage == SemanticStorage.Passages ? index.Bodies : null;

				for (int start = 0; start < result.Count; start += 32) {
					var page = await result.ReadRangeAsync (start, Math.Min (32, result.Count - start), cancellationToken).ConfigureAwait (false);
					var bodies = await CachedBody.ReadAsync (archive, target.Account, page, cancellationToken).ConfigureAwait (false);
					var scores = RankPassages (bodies, terms, encoder, prompt, passages, cancellationToken);

					foreach (var (position, (text, score)) in scores) {
						if (page[position] is not IFolderEntry entry || entry is InboxRow { Deleted: true })
							continue;

						var hit = new SearchHit (target, path, entry, null);

						best.Add ((new ScoutSource (hit, Normalize (text), query), score));
					}

					best = best.OrderByDescending (item => item.Score).ThenByDescending (item => item.Source.Hit.Received)
						.DistinctBy (item => item.Source.Passage).Take (SemanticSearch.Limit).ToList ();

					progress = progress with { Examined = progress.Examined + page.Count };
					Progress?.Report (progress);
				}
			}

			var verified = new List<(ScoutSource Source, float Score)> ();
			var alternatives = new CachedBody ();

			for (int i = 0; i < best.Count; i++) {
				var candidate = best[i].Source;
				var body = await ReadBodyAsync (candidate, cancellationToken).ConfigureAwait (false);

				if (string.IsNullOrEmpty (body))
					continue;

				if (ContainsPassage (body, candidate.Passage, cancellationToken))
					verified.Add (best[i]);
				else
					alternatives.Parts.Add ((i, body));

				if (verified.Count == MaxSources)
					break;
			}

			// Search sees every MIME alternative and image description. Only the reader's
			// visible text can supply a replacement passage, and it must earn its own score.
			if (alternatives.Parts.Count > 0) {
				var scores = RankPassages (alternatives, terms, encoder, prompt, null, cancellationToken);

				foreach (var (position, (text, score)) in scores)
					verified.Add ((best[position].Source with { Passage = Normalize (text) }, score));
			}

			return verified.OrderByDescending (item => item.Score).ThenByDescending (item => item.Source.Hit.Received)
				.Select (item => item.Source).DistinctBy (item => item.Passage).Take (MaxSources).ToArray ();
		}

		static Dictionary<int, (string Text, float Score)> RankPassages (CachedBody bodies, string[] terms,
			ISemanticEncoder? encoder, SemanticPrompt? prompt, SemanticIndex? index, CancellationToken cancellationToken)
		{
			var scores = new Dictionary<int, (string Text, float Score)> ();

			if (encoder != null && prompt != null) {
				SemanticSearch.Process (bodies.Passages (encoder.Passages, cancellationToken), index,
					encoder.Encode, cancellationToken, (position, text, vector) =>
						Rank (scores, position, text, terms, prompt.Score (vector, text)));
			} else {
				foreach (var (position, text) in bodies.Passages (Windows, cancellationToken))
					Rank (scores, position, text, terms, null);
			}

			return scores;
		}

		static void Rank (Dictionary<int, (string Text, float Score)> scores, int position, string text, string[] terms, float? semantic)
		{
			if (text.Length > PassageLength || string.IsNullOrWhiteSpace (text))
				return;

			int matches = terms.Count (term => SemanticPrompt.IndexOfTerm (text, term) >= 0);
			float lexical = (float) matches / terms.Length;

			// A loose search hit isn't necessarily strong enough to share with the chat server.
			if (lexical < 0.5f && semantic is not >= 0.3f)
				return;

			float score = lexical + semantic.GetValueOrDefault ();

			if (!scores.TryGetValue (position, out var previous) || score > previous.Score)
				scores[position] = (text, score);
		}

		static bool ContainsPassage (string body, string passage, CancellationToken cancellationToken)
		{
			return Normalize (CachedBody.WithoutQuotes (body, cancellationToken)).Contains (passage, StringComparison.Ordinal);
		}

		/// <summary>
		/// Rechecks the membership, filter and exact passage against the current cached original.
		/// </summary>
		/// <returns>Visible body text for a read-only preview, or null if the evidence is no longer available.</returns>
		internal async Task<string?> ReadAsync (ScoutSource citation, CancellationToken cancellationToken)
		{
			var body = await ReadBodyAsync (citation, cancellationToken).ConfigureAwait (false);

			return body != null && ContainsPassage (body, citation.Passage, cancellationToken) ? body : null;
		}

		async Task<string?> ReadBodyAsync (ScoutSource citation, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested ();

			try {
				var hit = citation.Hit.Refresh (archive, cancellationToken);

				if (hit == null || hit.Entry is InboxRow { Deleted: true })
					return null;

				var folder = source (hit.Folder);

				if (citation.Query.Text.Length > 0) {
					var result = await folder.QueryCachedAsync (citation.Query, cancellationToken).ConfigureAwait (false);

					bool matches = hit.Entry switch {
						ArchiveRow local => result.LocalUids?.Contains (local.Uid) == true,
						InboxRow remote => result.CachedKeys?.Contains (remote.Key) == true,
						_ => false
					};

					if (!matches)
						return null;
				}

				using var stream = folder.OpenContent (hit.Entry);

				return ScoutMail.BodyText (MessageContent.Read (stream, cancellationToken));
			} catch (Exception ex) when (ex is IOException or InvalidDataException or FormatException or MessageNotFoundException or
				FolderNotFoundException or KeyNotFoundException or UnauthorizedAccessException) {
				Trace.TraceWarning ("Scout source unavailable ({0}).", ex.GetType ().Name);
				return null;
			}
		}
	}
}
