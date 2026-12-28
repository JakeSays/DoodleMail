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
	/// </summary>
	/// <remarks>
	/// Sent is the calendar date in the verified original's Date header, not the mailbox arrival date.
	/// </remarks>
	internal sealed record ScoutSource (SearchHit Hit, string Passage, FolderQuery Query, DateOnly? Sent = null);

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
		sealed record Candidate (SearchMembership Message, string Passage, uint Matches, float Semantic);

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
		/// Selects the index for a mailbox and encoder without enabling persistence.
		/// </summary>
		internal Func<Guid?, EmbeddingProfile, SemanticIndex> IndexFor { get; init; } = SemanticIndex.ForAccount;

		/// <summary>
		/// Gets the memory-only cache shared by the window's queued searches.
		/// </summary>
		internal ScoutPassageCache Cache { get; init; } = new ScoutPassageCache ();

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

		static async Task<SearchMembership[]> LocalPageAsync (FolderResult result, Location target, string path, int start, int count, CancellationToken cancellationToken)
		{
			var page = await result.ReadRangeAsync (start, count, cancellationToken).ConfigureAwait (false);

			return page.Values.Cast<ArchiveRow> ().Select (row => new SearchMembership (target, path, row.EmailId, row.Received, row.Uid)).ToArray ();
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

			using var timing = ActionTiming.Start ("scout.search");
			var queries = new List<string> ();
			var prompt = encoder == null ? null : new SemanticPrompt (topic, text => {
				queries.Add (text);
				return encoder.EncodeQuery (text);
			}, cancellationToken, encoder.Profile);
			var progress = new ScoutSearchProgress (query.Text, terms, queries, folders.Length, 0);
			var frequencies = new int[terms.Length];
			var keywords = terms.Select (_ => new List<Candidate> ()).ToArray ();
			var semantic = new List<Candidate> ();
			var inventories = new Dictionary<Guid, Dictionary<Guid, ScoutPassageCache.Stamp>> ();
			Func<string, CancellationToken, IEnumerable<string>> split = encoder == null ? Windows : encoder.Passages;
			TimeSpan pagesTime = default, bodiesTime = default, scanTime = default;
			int requested = 0, documents = 0, scanned = 0, encoded = 0, reused = 0, skipped = 0;

			timing.Mark ("prompt", requested: queries.Count);
			Progress?.Report (progress);

			foreach (var (target, path) in folders) {
				cancellationToken.ThrowIfCancellationRequested ();

				var started = Stopwatch.GetTimestamp ();
				Dictionary<Guid, ScoutPassageCache.Stamp>? originals = null;
				MailAccount? imap = null;
				FolderResult? local = null;
				var remote = new List<SearchMembership> ();

				try {
					var folder = source (target);

					if (folder is ImapFolderSource cached && target.Account is { } account) {
						var arrivals = cached.CachedArrivals (query, cancellationToken);

						if (arrivals.Length == 0) {
							timing.MarkSince ("folder.query", started);
							continue;
						}

						imap = account;
						if (!inventories.TryGetValue (imap.Id, out originals))
							inventories[imap.Id] = originals = ScoutPassageCache.Originals (imap, cancellationToken);

						foreach (var (key, date, deleted) in arrivals) {
							cancellationToken.ThrowIfCancellationRequested ();

							if (deleted != true && originals.ContainsKey (key))
								remote.Add (new SearchMembership (target, path, key, date));
						}

						if (remote.Count < arrivals.Length) {
							skipped += arrivals.Length - remote.Count;
							progress = progress with { Examined = progress.Examined + arrivals.Length - remote.Count };
							Progress?.Report (progress);
						}
					} else {
						local = await folder.QueryCachedAsync (query, cancellationToken).ConfigureAwait (false);
					}
				} catch (Exception ex) when (ex is FolderNotFoundException or KeyNotFoundException or FileNotFoundException or DirectoryNotFoundException) {
					Trace.TraceWarning ("Scout folder unavailable ({0}).", ex.GetType ().Name);
					continue;
				}

				timing.MarkSince ("folder.query", started);

				var index = encoder == null ? null : IndexFor (imap?.Id, encoder.Profile);
				var passages = index?.Storage == SemanticStorage.Passages ? index.Bodies : null;
				int pageSize = imap == null ? 32 : 128;
				int length = local?.Count ?? remote.Count;

				for (int start = 0; start < length; start += pageSize) {
					int count = Math.Min (pageSize, length - start);
					var seen = new Dictionary<int, uint> ();
					IEnumerable<(int Position, string Text)> texts;

					started = Stopwatch.GetTimestamp ();
					IReadOnlyList<SearchMembership> page = local == null ? remote.GetRange (start, count) :
						await LocalPageAsync (local, target, path, start, count, cancellationToken).ConfigureAwait (false);
					pagesTime += Stopwatch.GetElapsedTime (started);

					// Release the offline account before inference so a refresh can
					// change the summary policy between pages.
					started = Stopwatch.GetTimestamp ();
					using (var lease = imap == null ? null : SemanticIndexer.OpenCache (ImapInbox.DirectoryFor (imap), imap.Id, cancellationToken)) {
						var batch = await Cache.ReadAsync (archive, imap?.Id, lease?.Account, originals, page,
							encoder?.Profile, split, cancellationToken).ConfigureAwait (false);

						texts = batch.Passages;
						reused += batch.Reused;
					}

					bodiesTime += Stopwatch.GetElapsedTime (started);
					requested += count;

					started = Stopwatch.GetTimestamp ();
					encoded += ScanPassages (texts, encoder, prompt, passages, cancellationToken, (position, text, score) => {
						scanned++;
						uint matches = MatchTerms (text, terms);

						seen[position] = seen.GetValueOrDefault (position) | matches;
						if (matches == 0 && score < MinimumSemantic)
							return;

						var candidate = new Candidate (page[position], Normalize (text), matches, score);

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

					scanTime += Stopwatch.GetElapsedTime (started);
					progress = progress with { Examined = progress.Examined + page.Count };
					Progress?.Report (progress);
				}
			}

			timing.MarkScan ("summaries", pagesTime, requested + skipped, progress.Examined - skipped);
			timing.MarkScan ("bodies", bodiesTime, progress.Examined - skipped, documents);
			timing.Mark ("passage-cache", requested: progress.Examined - skipped, returned: reused);
			timing.MarkScan ("passages", scanTime, scanned, encoded);

			var weights = frequencies.Select (count => 1 + MathF.Log ((documents + 1f) / (count + 1f))).ToArray ();
			float total = weights.Sum ();
			var candidates = keywords.SelectMany (list => list).Concat (semantic).Distinct ();
			var best = Ranked (candidates.Select (item => (item, Score (item.Matches, item.Semantic, weights, total))))
				.Take (SemanticSearch.Limit).ToArray ();
			var verified = new List<(Candidate Candidate, float Score)> ();
			var hits = new Dictionary<SearchMembership, (SearchHit Hit, DateOnly? Sent)> ();
			var alternatives = new CachedBody ();
			var verification = Stopwatch.GetTimestamp ();

			for (int i = 0; i < best.Length; i++) {
				var candidate = best[i].Candidate;
				var evidence = await ReadBodyAsync (candidate.Message, query, cancellationToken).ConfigureAwait (false);

				if (evidence is not { } current || string.IsNullOrEmpty (current.Body))
					continue;

				hits[candidate.Message] = (current.Hit, current.Sent);
				if (ContainsPassage (current.Body, candidate.Passage, cancellationToken))
					verified.Add (best[i]);
				else
					alternatives.Parts.Add ((i, current.Body));

				if (verified.Count == MaxSources)
					break;
			}

			// Search sees every MIME alternative and image description. Only the reader's
			// visible text can supply a replacement passage, and it must earn its own score.
			if (alternatives.Parts.Count > 0) {
				var replacements = new Dictionary<int, (Candidate Candidate, float Score)> ();

				ScanPassages (alternatives.Passages (split, cancellationToken), encoder, prompt, null, cancellationToken, (position, text, similarity) => {
					uint matches = MatchTerms (text, terms);
					float score = Score (matches, similarity, weights, total);

					if (score <= 0 || (replacements.TryGetValue (position, out var previous) && previous.Score >= score))
						return;

					replacements[position] = (new Candidate (best[position].Candidate.Message, Normalize (text), matches, similarity), score);
				});
				verified.AddRange (replacements.Values);
			}

			timing.MarkScan ("verify", Stopwatch.GetElapsedTime (verification), best.Length, verified.Count);

			if (verified.Count == 0)
				return [];

			// Only evidence the reader can verify sets the bar for the other sources.
			float cutoff = verified.Max (item => item.Score) * RelativeCutoff;

			return Ranked (verified).TakeWhile (item => item.Score >= cutoff).Take (MaxSources).Select (item => {
				var (hit, sent) = hits[item.Candidate.Message];

				return new ScoutSource (hit, item.Candidate.Passage, query, sent);
			}).ToArray ();
		}

		static int ScanPassages (IEnumerable<(int Position, string Text)> passages, ISemanticEncoder? encoder, SemanticPrompt? prompt,
			SemanticIndex? index, CancellationToken cancellationToken, Action<int, string, float> visit)
		{
			int encoded = 0;

			if (encoder != null && prompt != null) {
				SemanticSearch.Process (passages, index, text => {
					encoded++;
					return encoder.Encode (text);
				}, cancellationToken, (position, text, vector) => {
					if (text.Length <= PassageLength)
						visit (position, text, prompt.Score (vector, text).GetValueOrDefault ());
				});
			} else {
				foreach (var (position, text) in passages) {
					cancellationToken.ThrowIfCancellationRequested ();

					if (!string.IsNullOrWhiteSpace (text))
						visit (position, text, 0);
				}
			}

			return encoded;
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
				.ThenByDescending (item => item.Semantic).ThenByDescending (item => item.Message.Received)
				.DistinctBy (item => item.Message).DistinctBy (item => item.Passage).Take (SemanticSearch.Limit).ToArray ();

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
				.ThenByDescending (item => item.Candidate.Message.Received)
				.DistinctBy (item => item.Candidate.Message).DistinctBy (item => item.Candidate.Passage);
		}

		static bool ContainsPassage (string body, string passage, CancellationToken cancellationToken)
		{
			return Normalize (CachedBody.WithoutQuotes (body, cancellationToken)).Contains (passage, StringComparison.Ordinal);
		}

		/// <summary>
		/// Rechecks the membership, filter, shared metadata and exact passage against the current cached original.
		/// </summary>
		/// <returns>Visible body text, or null if the evidence is no longer available.</returns>
		internal async Task<string?> ReadAsync (ScoutSource citation, CancellationToken cancellationToken)
		{
			var evidence = await ReadBodyAsync (citation.Hit.Membership, citation.Query, cancellationToken).ConfigureAwait (false);

			if (evidence is not { } current || current.Sent != citation.Sent || current.Hit.Subject != citation.Hit.Subject ||
				current.Hit.Received?.Date != citation.Hit.Received?.Date)
				return null;

			return ContainsPassage (current.Body, citation.Passage, cancellationToken) ? current.Body : null;
		}

		async Task<(SearchHit Hit, string Body, DateOnly? Sent)?> ReadBodyAsync (SearchMembership message, FolderQuery query, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested ();

			try {
				var hit = message.Resolve (archive, cancellationToken);

				if (hit == null || hit.Entry is InboxRow { Deleted: true })
					return null;

				var folder = source (hit.Folder);

				if (query.Text.Length > 0) {
					bool matches = hit.Entry switch {
						ArchiveRow local => (await folder.QueryCachedAsync (query, cancellationToken).ConfigureAwait (false)).LocalUids?.Contains (local.Uid) == true,
						InboxRow remote when folder is ImapFolderSource cached => cached.CachedArrivals (query, cancellationToken).Any (row => row.Key == remote.Key),
						_ => false
					};

					if (!matches)
						return null;
				}

				using var stream = folder.OpenContent (hit.Entry);
				var content = MessageContent.Read (stream, cancellationToken);
				DateOnly? sent = content.Headers.Date is { } date ? DateOnly.FromDateTime (date.Date) : null;

				return (hit, ScoutMail.BodyText (content), sent);
			} catch (Exception ex) when (ex is IOException or InvalidDataException or FormatException or MessageNotFoundException or
				FolderNotFoundException or KeyNotFoundException or UnauthorizedAccessException) {
				Trace.TraceWarning ("Scout source unavailable ({0}).", ex.GetType ().Name);
				return null;
			}
		}
	}
}
