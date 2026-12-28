// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.IO;
using System.Numerics;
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
		const int MaxTerms = sizeof (uint) * 8;
		const float MinimumSemantic = 0.3f;
		// A perfect paraphrase with no literal overlap scores 0.75 in SemanticPrompt.
		const float RelativeCutoff = 0.75f;

		// One bit per query term lets overlapping passages and MIME alternatives count
		// only once for document frequency, without keeping every message in memory.
		sealed record Candidate (ScoutSource Source, uint Matches, float Semantic);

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
				.Where (word => !stopWords.Contains (word)).Distinct (StringComparer.OrdinalIgnoreCase).Take (MaxTerms).ToArray ();

			if (terms.Length == 0)
				return [];

			var queries = new List<string> ();
			var prompt = encoder == null ? null : new SemanticPrompt (topic, text => {
				queries.Add (text);
				return encoder.EncodeQuery (text);
			}, cancellationToken, encoder.Profile);
			var progress = new ScoutSearchProgress (query.Text, terms, queries, folders.Length, 0);
			var frequencies = new int[terms.Length];
			var keywords = terms.Select (_ => new List<Candidate> ()).ToArray ();
			var semantic = new List<Candidate> ();
			int documents = 0;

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
					var seen = new Dictionary<int, uint> ();
					var hits = new Dictionary<int, SearchHit> ();

					ScanPassages (bodies, encoder, prompt, passages, cancellationToken, (position, text, score) => {
						if (page[position] is not IFolderEntry entry || entry is InboxRow { Deleted: true })
							return;

						uint matches = MatchTerms (text, terms);

						seen[position] = seen.GetValueOrDefault (position) | matches;
						if (matches == 0 && score < MinimumSemantic)
							return;

						if (!hits.TryGetValue (position, out var hit))
							hits[position] = hit = new SearchHit (target, path, entry, null);

						var candidate = new Candidate (new ScoutSource (hit, Normalize (text), query), matches, score);

						// Rarity isn't known until the last folder. Reserve space for each
						// keyword so common terms cannot crowd out a rare name on an early page.
						for (uint bits = matches; bits != 0; bits &= bits - 1)
							Keep (keywords[BitOperations.TrailingZeroCount (bits)], candidate, byMeaning: false);

						if (score >= MinimumSemantic)
							Keep (semantic, candidate, byMeaning: true);
					});

					documents += seen.Count;
					foreach (uint matches in seen.Values) {
						for (uint bits = matches; bits != 0; bits &= bits - 1)
							frequencies[BitOperations.TrailingZeroCount (bits)]++;
					}

					progress = progress with { Examined = progress.Examined + page.Count };
					Progress?.Report (progress);
				}
			}

			var weights = frequencies.Select (count => 1 + MathF.Log ((documents + 1f) / (count + 1f))).ToArray ();
			float total = weights.Sum ();
			var candidates = keywords.SelectMany (list => list).Concat (semantic).Distinct ();
			var best = Ranked (candidates.Select (item => (item, Score (item.Matches, item.Semantic, weights, total))))
				.Take (SemanticSearch.Limit).ToArray ();
			var verified = new List<(Candidate Candidate, float Score)> ();
			var alternatives = new CachedBody ();

			for (int i = 0; i < best.Length; i++) {
				var candidate = best[i].Candidate.Source;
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
				var replacements = new Dictionary<int, (Candidate Candidate, float Score)> ();

				ScanPassages (alternatives, encoder, prompt, null, cancellationToken, (position, text, similarity) => {
					uint matches = MatchTerms (text, terms);
					float score = Score (matches, similarity, weights, total);

					if (score <= 0 || (replacements.TryGetValue (position, out var previous) && previous.Score >= score))
						return;

					var source = best[position].Candidate.Source with { Passage = Normalize (text) };

					replacements[position] = (new Candidate (source, matches, similarity), score);
				});
				verified.AddRange (replacements.Values);
			}

			if (verified.Count == 0)
				return [];

			// Only evidence the reader can verify sets the bar for the other sources.
			float cutoff = verified.Max (item => item.Score) * RelativeCutoff;

			return Ranked (verified).TakeWhile (item => item.Score >= cutoff)
				.Take (MaxSources).Select (item => item.Candidate.Source).ToArray ();
		}

		static void ScanPassages (CachedBody bodies, ISemanticEncoder? encoder, SemanticPrompt? prompt,
			SemanticIndex? index, CancellationToken cancellationToken, Action<int, string, float> visit)
		{
			if (encoder != null && prompt != null) {
				SemanticSearch.Process (bodies.Passages (encoder.Passages, cancellationToken), index, encoder.Encode, cancellationToken,
					(position, text, vector) => {
						if (text.Length <= PassageLength)
							visit (position, text, prompt.Score (vector, text).GetValueOrDefault ());
					});
			} else {
				foreach (var (position, text) in bodies.Passages (Windows, cancellationToken)) {
					if (!string.IsNullOrWhiteSpace (text))
						visit (position, text, 0);
				}
			}
		}

		static uint MatchTerms (string text, string[] terms)
		{
			uint matches = 0;

			for (int i = 0; i < terms.Length; i++) {
				if (SemanticPrompt.IndexOfTerm (text, terms[i]) >= 0)
					matches |= 1u << i;
			}

			return matches;
		}

		static void Keep (List<Candidate> candidates, Candidate candidate, bool byMeaning)
		{
			candidates.Add (candidate);
			if (candidates.Count < SemanticSearch.Limit * 2)
				return;

			var best = candidates.OrderByDescending (item => byMeaning ? item.Semantic : BitOperations.PopCount (item.Matches))
				.ThenByDescending (item => item.Semantic).ThenByDescending (item => item.Source.Hit.Received)
				.DistinctBy (item => item.Source.Hit).DistinctBy (item => item.Source.Passage).Take (SemanticSearch.Limit).ToArray ();

			candidates.Clear ();
			candidates.AddRange (best);
		}

		static float Score (uint matches, float semantic, float[] weights, float total)
		{
			float matched = 0;

			for (uint bits = matches; bits != 0; bits &= bits - 1)
				matched += weights[BitOperations.TrailingZeroCount (bits)];

			float lexical = matched / total;

			if (lexical < 0.5f && semantic < MinimumSemantic)
				return 0;

			// The semantic scorer already includes keyword overlap. Adding the two
			// would let a weak match on both outrank a complete keyword match.
			return Math.Max (lexical, semantic);
		}

		static IEnumerable<(Candidate Candidate, float Score)> Ranked (IEnumerable<(Candidate Candidate, float Score)> candidates)
		{
			return candidates.Where (item => item.Score > 0)
				.OrderByDescending (item => item.Score).ThenByDescending (item => item.Candidate.Semantic)
				.ThenByDescending (item => item.Candidate.Source.Hit.Received)
				.DistinctBy (item => item.Candidate.Source.Hit).DistinctBy (item => item.Candidate.Source.Passage);
		}

		static bool ContainsPassage (string body, string passage, CancellationToken cancellationToken)
		{
			return Normalize (CachedBody.WithoutQuotes (body, cancellationToken)).Contains (passage, StringComparison.Ordinal);
		}

		/// <summary>
		/// Rechecks the membership, filter and exact passage against the current cached original.
		/// </summary>
		/// <returns>Visible body text, or null if the evidence is no longer available.</returns>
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
