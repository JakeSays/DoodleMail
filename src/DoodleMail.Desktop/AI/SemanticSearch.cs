// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using DoodleMail.Storage;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Captures a ranked row at its original position in one folder result, before conversation grouping.
	/// </summary>
	/// <param name="Position">Zero-based position in the folder snapshot.</param>
	/// <param name="Row">Original membership used for message actions.</param>
	/// <param name="Score">Best accepted summary or passage score.</param>
	/// <param name="Excerpt">Display text from the winning body passage, or null when the summary won.</param>
	internal sealed record SemanticMatch (int Position, IFolderEntry Row, float Score, string? Excerpt);

	/// <summary>
	/// Encodes one topic and its context once for all folders in a search.
	/// </summary>
	internal sealed class SemanticPrompt
	{
		static readonly HashSet<string> connectors = new HashSet<string> (StringComparer.OrdinalIgnoreCase) {
			"a", "an", "and", "for", "from", "in", "my", "of", "on", "or", "the", "to", "with"
		};
		readonly float[][] contexts;
		readonly bool[] preservesTopic;
		readonly int mostInfluential;
		readonly float[] query;
		readonly float[]? exampleSummary;
		readonly string[] terms;
		readonly string? topic;

		/// <summary>
		/// Uses the normalized body of the example as the query and its summary as
		/// secondary evidence. For a bodyless example the summary is the query instead.
		/// </summary>
		internal SemanticPrompt (float[] message, EmbeddingProfile profile, float[]? summary)
		{
			Profile = profile;
			exampleSummary = summary;
			query = message;
			terms = [];
			contexts = [];
			preservesTopic = [];
		}

		/// <summary>
		/// Encodes the topic and all of its context queries with the same session.
		/// </summary>
		internal SemanticPrompt (string topic, ISemanticEncoder encoder, CancellationToken cancellationToken) :
			this (topic, encoder.EncodeQuery, cancellationToken, encoder.Profile)
		{
		}

		/// <summary>
		/// Encodes the complete description. For compound topics, also leave out one
		/// word at a time. Require at least three remaining words for context and
		/// skip the extra encodings for long descriptions.
		/// </summary>
		internal SemanticPrompt (string topic, Func<string, float[]> encode, CancellationToken cancellationToken, EmbeddingProfile profile)
		{
			ArgumentException.ThrowIfNullOrWhiteSpace (topic);

			cancellationToken.ThrowIfCancellationRequested ();

			this.topic = topic;
			Profile = profile;
			terms = topic.Split ((char[]?) null, StringSplitOptions.RemoveEmptyEntries)
				.Where (word => !connectors.Contains (word)).Distinct (StringComparer.OrdinalIgnoreCase).ToArray ();
			query = encode (topic);

			if (query.Length != profile.Dimensions)
				throw new InvalidDataException ("Unexpected query embedding dimensions.");

			contexts = terms.Length is >= 4 and <= 8 ? new float[terms.Length][] : [];
			preservesTopic = new bool[contexts.Length];

			float leastSimilar = float.MaxValue;

			for (int i = 0; i < contexts.Length; i++) {
				cancellationToken.ThrowIfCancellationRequested ();

				contexts[i] = encode (string.Join (' ', terms.Where ((_, index) => index != i)));
				float retained = CosineSimilarity (contexts[i]);

				preservesTopic[i] = retained >= 0.8f;

				if (retained < leastSimilar) {
					mostInfluential = i;
					leastSimilar = retained;
				}
			}
		}

		/// <summary>
		/// Gets the vector space required for scoring this topic.
		/// </summary>
		internal EmbeddingProfile Profile { get; }

		/// <summary>
		/// Computes cosine similarity as the dot product of two unit vectors of equal length.
		/// </summary>
		static float Similarity (float[] vector, float[] prompt)
		{
			float score = 0;

			if (vector.Length != prompt.Length)
				throw new InvalidDataException ("The query and message embedding dimensions do not match.");

			for (int i = 0; i < prompt.Length; i++)
				score += prompt[i] * vector[i];

			return score;
		}

		/// <summary>
		/// Compares a normalized message vector to the whole query without lexical
		/// boosting or the partial-match checks used for compound topics.
		/// </summary>
		internal float CosineSimilarity (float[] vector)
		{
			return Similarity (vector, query);
		}

		/// <summary>
		/// Returns the blended score, or no score for weak or ambiguous evidence.
		/// Complete literal matches always count for typed descriptions.
		/// </summary>
		/// <remarks>
		/// When both messages have bodies, compare the candidate summary only with
		/// the example body. Matching generic summaries alone cannot justify a hit.
		/// </remarks>
		/// <param name="vector">Normalized candidate summary or passage vector.</param>
		/// <param name="text">Candidate text for lexical matching.</param>
		/// <param name="summaryWithBody">True only for a summary whose message also supplied a nonblank passage.</param>
		internal float? Score (float[] vector, string text, bool summaryWithBody = false)
		{
			float similarity = CosineSimilarity (vector);

			if (topic == null) {
				// Close a quarter of the gap only when the summary is a better match.
				// Equal evidence adds nothing; a generic summary cannot dilute a body match.
				if (exampleSummary != null && !summaryWithBody)
					similarity += 0.25f * Math.Max (0, Similarity (vector, exampleSummary) - similarity);

				return similarity >= 0.25f ? similarity : null;
			}

			float lexical = LexicalScore (text, topic);

			if (lexical < 0.5f && Profile == SemanticModel.MiniLM && similarity < (terms.Length == 1 ? 0.25f : 0.2f))
				return null;

			float? relevance = contexts.Length != 0 && lexical < 0.5f ? ContextualSimilarity (vector, text, lexical, similarity) : similarity;

			return 0.75f * relevance + 0.25f * lexical;
		}

		/// <summary>
		/// Compares a partial match or paraphrase with versions of the topic missing one
		/// word at a time. Returns null when the remaining context does not support the match.
		/// </summary>
		float? ContextualSimilarity (float[] vector, string text, float lexical, float similarity)
		{
			float weakestMatch = float.MaxValue, strongest = float.MinValue, withoutKey = 0;

			for (int i = 0; i < contexts.Length; i++) {
				float support = Similarity (vector, contexts[i]);

				if (lexical == 0) {
					// Reject paraphrases that collapse when the query barely changes.
					if (preservesTopic[i] && support < similarity * 0.5f)
						return null;

					if (i == mostInfluential)
						withoutKey = support;
				} else if (preservesTopic[i] || IndexOfTerm (text, terms[i]) >= 0) {
					weakestMatch = Math.Min (weakestMatch, support);
				}

				strongest = Math.Max (strongest, support);
			}

			// Require the rest of the topic to support a shared word like "flash".
			// Dropping an unmatched word can legitimately erase a paraphrase.
			if (lexical > 0)
				return weakestMatch >= Math.Max (0.2f, 0.375f * strongest) ? similarity : null;

			// A borderline paraphrase needs independent support from a shorter query.
			if (similarity < 0.25f)
				return similarity >= 0.2f && (similarity + strongest) / 2 >= 0.25f ? similarity : null;

			// Prefer paraphrases that depend on the query's most influential
			// term over passages that match only the surrounding language.
			return Math.Clamp (similarity + 0.25f * (similarity - withoutKey), 0.25f, 1f);
		}

		/// <summary>
		/// Gives the complete phrase a score of one. Otherwise, a multi-word topic
		/// earns half the fraction of its distinct non-connector words found in the text.
		/// </summary>
		float LexicalScore (string text, string phrase)
		{
			if (IndexOfTerm (text, phrase) >= 0)
				return 1;

			if (terms.Length < 2)
				return 0;

			int found = 0;

			foreach (var term in terms) {
				if (IndexOfTerm (text, term) >= 0)
					found++;
			}

			return 0.5f * found / terms.Length;
		}

		/// <summary>
		/// Finds the first case-insensitive occurrence not adjacent to a letter or digit,
		/// or returns -1 when no such occurrence exists.
		/// </summary>
		internal static int IndexOfTerm (string text, string term)
		{
			int index;

			for (int start = 0; (index = text.IndexOf (term, start, StringComparison.OrdinalIgnoreCase)) >= 0; start = index + 1) {
				int end = index + term.Length;

				if ((index == 0 || !char.IsLetterOrDigit (text[index - 1])) && (end == text.Length || !char.IsLetterOrDigit (text[end])))
					return index;
			}

			return -1;
		}

		/// <summary>
		/// Starts the preview near the complete topic or the first matching word.
		/// For a paraphrase, show the beginning of the winning passage.
		/// </summary>
		internal string PassageExcerpt (string text)
		{
			if (topic == null)
				return text;

			int first = IndexOfTerm (text, topic);

			if (first < 0) {
				foreach (var term in terms) {
					int index = IndexOfTerm (text, term);

					if (index >= 0 && (first < 0 || index < first))
						first = index;
				}
			}

			if (first <= 24)
				return text;

			int start = first - 24;

			if (char.IsLowSurrogate (text[start]))
				start--;

			return string.Concat ("\u2026", text.AsSpan (start).TrimStart ());
		}
	}

	/// <summary>
	/// Ranks only the cached rows of a filtered view. Queries and message text stay in memory.
	/// </summary>
	/// <remarks>
	/// Reuse vectors across descriptions in the same scope, not positions or membership IDs. An updated
	/// preview needs a new vector, and identical text in two folders still yields two hits.
	/// </remarks>
	internal sealed class SemanticSearch
	{
		/// <summary>
		/// Limits the shortlist across the entire selected scope, not per mailbox.
		/// </summary>
		internal const int Limit = 20;

		/// <summary>
		/// Keeps summary and passage vectors together for one encoder revision so a
		/// previous search can finish without writing into a new encoder's cache.
		/// </summary>
		sealed class VectorCache
		{
			/// <summary>
			/// Identifies the vector space shared by both collections.
			/// </summary>
			internal readonly EmbeddingProfile Profile;

			/// <summary>
			/// Maps the digest of a subject and preview to their combined vector.
			/// </summary>
			internal readonly ConcurrentDictionary<string, float[]> Summaries = new ConcurrentDictionary<string, float[]> ();

			/// <summary>
			/// Maps the digest of each retained body passage to its vector, independent of folder membership.
			/// </summary>
			internal readonly ConcurrentDictionary<string, float[]> Bodies = new ConcurrentDictionary<string, float[]> ();

			/// <summary>
			/// Limits cached passage vectors to 12 MiB of components, regardless of encoder width.
			/// </summary>
			internal int BodyCapacity => 12 * 1024 * 1024 / sizeof (float) / Profile.Dimensions;

			/// <summary>
			/// Starts empty caches for one encoder revision and vector width.
			/// </summary>
			internal VectorCache (EmbeddingProfile profile)
			{
				Profile = profile;
			}
		}

		readonly Lock gate = new Lock ();
		VectorCache? cache;

		/// <summary>
		/// Reuses the current cache only when the encoder revision and vector width both match.
		/// </summary>
		VectorCache GetCache (EmbeddingProfile profile)
		{
			lock (gate) {
				// A canceled search may still be finishing a page. Never let it
				// populate a new encoder's cache with vectors from its own session.
				if (cache == null || cache.Profile != profile)
					cache = new VectorCache (profile);

				return cache;
			}
		}

		/// <summary>
		/// Combines the same summary fields for foreground searches and background indexing.
		/// </summary>
		internal static string Summary (string? subject, string? preview)
		{
			return string.Concat (subject, "\n", preview);
		}

		/// <summary>
		/// Builds a similarity query from a single selected message, separating its
		/// reply from quoted correspondence before the encoder creates overlapping passages.
		/// </summary>
		internal SemanticPrompt ForMessage (IMessageListItem message, CachedBody bodies, ISemanticEncoder encoder,
			CancellationToken cancellationToken, SemanticIndex? index = null)
		{
			var (reply, history) = bodies.SplitReply (cancellationToken);

			return ForMessage (message, reply.Passages (encoder.Passages, cancellationToken, forSimilarity: true), encoder.Profile, encoder.Encode,
				cancellationToken, index, history.Parts.Count == 0 ? null : history.Passages (encoder.Passages, cancellationToken, forSimilarity: true));
		}

		static float[]? PassageCentroid (IEnumerable<(int Position, string Text)> passages, EmbeddingProfile profile,
			Func<string, float[]> encode, CancellationToken cancellationToken, SemanticIndex? index, VectorCache? memory, out int length)
		{
			var sum = new float[profile.Dimensions];
			int characters = 0;

			Process (passages, index, encode, cancellationToken, (_, text, vector) => {
				if (vector.Length != sum.Length)
					throw new InvalidDataException ("Unexpected message embedding dimensions.");

				characters += text.AsSpan ().Trim ().Length;

				for (int i = 0; i < sum.Length; i++)
					sum[i] += vector[i];
			}, memory?.Bodies, memory?.BodyCapacity ?? 0);

			length = characters;
			return Normalize (sum);
		}

		static float[]? Normalize (float[] vector)
		{
			float norm = MathF.Sqrt (vector.Sum (value => value * value));

			if (!float.IsFinite (norm))
				throw new InvalidDataException ("Invalid message embedding.");

			if (norm == 0)
				return null;

			for (int i = 0; i < vector.Length; i++)
				vector[i] /= norm;

			return vector;
		}

		/// <summary>
		/// Builds a local similarity query from a message summary and its cached body passages.
		/// </summary>
		/// <remarks>
		/// Normalize the reply and history separately so a long thread cannot outweigh
		/// a reply by passage count. History gets more influence on brief acknowledgments
		/// and supplies the body when there is no reply. Its vectors and the combined
		/// query are transient. Without usable passages, use the summary alone.
		/// </remarks>
		/// <exception cref="InvalidDataException">
		/// The message has no usable cached text or the index uses a different encoder.
		/// </exception>
		internal SemanticPrompt ForMessage (IMessageListItem message, IEnumerable<(int Position, string Text)> passages,
			EmbeddingProfile profile, Func<string, float[]> encode, CancellationToken cancellationToken, SemanticIndex? index = null,
			IEnumerable<(int Position, string Text)>? history = null)
		{
			cancellationToken.ThrowIfCancellationRequested ();
			if (index != null && index.Profile != profile)
				throw new InvalidDataException ("The search index and query use different embedding models.");

			var memory = GetCache (profile);
			var bodyIndex = index?.Bodies;
			var summary = Summary (message.Subject == "(no subject)" ? null : message.Subject, message.Preview);
			var body = PassageCentroid (passages, profile, encode, cancellationToken, bodyIndex?.Enabled == true ? bodyIndex : null, memory, out int length);
			float[]? summaryVector = null;

			if (history != null && PassageCentroid (history, profile, encode, cancellationToken, null, null, out _) is { } context) {
				if (body == null) {
					body = context;
				} else {
					float weight = length <= 32 ? 0.75f : 0.15f;

					for (int i = 0; i < body.Length; i++)
						body[i] += weight * context[i];

					body = Normalize (body);
				}
			}

			Process ([(0, summary)], index, encode, cancellationToken, (_, _, vector) => {
				if (vector.Length != profile.Dimensions)
					throw new InvalidDataException ("Unexpected message embedding dimensions.");

				float squared = vector.Sum (value => value * value);

				if (!float.IsFinite (squared) || squared == 0)
					throw new InvalidDataException ("Invalid message summary embedding.");

				summaryVector = vector;
			}, memory.Summaries);

			cancellationToken.ThrowIfCancellationRequested ();

			if (body != null)
				return new SemanticPrompt (body, profile, summaryVector);

			if (summaryVector != null)
				return new SemanticPrompt (summaryVector, profile, null);

			throw new InvalidDataException ("The selected message has no usable cached text to compare.");
		}

		/// <summary>
		/// Resolves distinct texts in bounded batches. Background work only populates the
		/// index; foreground work scores each occurrence against its own result position.
		/// </summary>
		/// <param name="input">Summary or passage text paired with its position in the folder result.</param>
		/// <param name="index">The enabled index for this kind of text, or null for memory-only search.</param>
		/// <param name="encode">Produces a normalized vector for uncached text.</param>
		/// <param name="cancellationToken">Cancels processing without undoing committed batches.</param>
		/// <param name="score">Receives each nonblank occurrence and its vector, or null to populate only the index.</param>
		/// <param name="memory">Optional digest-to-vector cache for searches without a persistent index.</param>
		/// <param name="capacity">Maximum number of entries to retain in the memory cache.</param>
		internal static void Process (IEnumerable<(int Position, string Text)> input, SemanticIndex? index,
			Func<string, float[]> encode, CancellationToken cancellationToken, Action<int, string, float[]>? score = null,
			ConcurrentDictionary<string, float[]>? memory = null, int capacity = int.MaxValue)
		{
			foreach (var batch in input.Chunk (score == null ? 16 : 128)) {
				cancellationToken.ThrowIfCancellationRequested ();

				var texts = new Dictionary<string, string> ();
				var rows = new List<(int Position, string Key)> (batch.Length);

				foreach (var (position, text) in batch) {
					if (string.IsNullOrWhiteSpace (text))
						continue;

					var key = Convert.ToHexString (SHA256.HashData (Encoding.UTF8.GetBytes (text)));

					texts.TryAdd (key, text);

					if (score != null)
						rows.Add ((position, key));
				}

				if (texts.Count == 0)
					continue;

				var resolved = index?.Resolve (texts, encode, cancellationToken) ?? new Dictionary<string, float[]> ();

				if (score == null)
					continue;

				int remaining = memory == null || index != null ? 0 : capacity - memory.Count;

				foreach (var (position, key) in rows) {
					cancellationToken.ThrowIfCancellationRequested ();

					var text = texts[key];

					if (!resolved.TryGetValue (key, out var vector) && (memory == null || !memory.TryGetValue (key, out vector))) {
						vector = encode (text);
						resolved.Add (key, vector);

						if (remaining > 0 && memory != null && memory.TryAdd (key, vector))
							remaining--;
					}

					score (position, text, vector);
				}
			}
		}

		/// <summary>
		/// Scores the supplied cache-only pages against a description or example message, retaining up to 20
		/// messages. A message contributes only its best summary or passage score, even
		/// when several parts or overlapping passages match.
		/// </summary>
		/// <remarks>
		/// Run on a worker thread. Only typed descriptions receive a boost for literal topic
		/// matches. With a persistent index, keep only a page of vectors
		/// in memory. Cancellation retains committed pages; always reread current memberships.
		/// </remarks>
		/// <param name="prompt">The topic or example message vectors shared across the search scope.</param>
		/// <param name="count">Number of positions in this folder's filtered snapshot.</param>
		/// <param name="readCached">Reads a start position and count, returning cached rows keyed by absolute position.</param>
		/// <param name="encode">Encodes summaries and passages in the prompt's vector space.</param>
		/// <param name="progress">Receives the number of snapshot positions scanned after each page.</param>
		/// <param name="cancellationToken">Cancels the scan without returning a partial shortlist.</param>
		/// <param name="index">The enabled summary index, or null to reuse only in-memory vectors.</param>
		/// <param name="readPassages">Supplies cached body passages by snapshot position, or null to rank summaries alone.</param>
		/// <param name="exclude">Identifies the example message to omit before reading bodies and selecting the shortlist.</param>
		/// <returns>Matches in descending score order and the count of positions evaluated, including rejected matches.</returns>
		internal async Task<(SemanticMatch[] Matches, int Scored)> RankAsync (SemanticPrompt prompt, int count,
			Func<int, int, CancellationToken, Task<IReadOnlyDictionary<int, object>>> readCached,
			Func<string, float[]> encode, IProgress<int> progress, CancellationToken cancellationToken, SemanticIndex? index = null,
			Func<IReadOnlyDictionary<int, object>, CancellationToken, Task<IEnumerable<(int Position, string Text)>>>? readPassages = null,
			Func<IFolderEntry, bool>? exclude = null)
		{
			cancellationToken.ThrowIfCancellationRequested ();

			if (index != null && index.Profile != prompt.Profile)
				throw new InvalidDataException ("The search index and query use different embedding models.");

			var best = new PriorityQueue<(IFolderEntry Row, string? Passage), (float Score, int ReversePosition)> ();
			var memory = GetCache (prompt.Profile);
			var bodyIndex = index?.Bodies;
			int scored = 0;

			if (bodyIndex?.Enabled != true)
				bodyIndex = null;

			for (int start = 0; start < count;) {
				cancellationToken.ThrowIfCancellationRequested ();

				int length = Math.Min (readPassages == null ? 128 : 32, count - start);
				var page = await readCached (start, length, cancellationToken).ConfigureAwait (false);

				if (exclude != null)
					page = page.Where (item => item.Value is IFolderEntry row && !exclude (row)).ToDictionary ();

				var scores = new Dictionary<int, (float? Score, string? Passage)> ();

				if (readPassages != null) {
					var passages = await readPassages (page, cancellationToken).ConfigureAwait (false);

					Process (passages, bodyIndex, encode, cancellationToken, (position, text, vector) => {
						var score = prompt.Score (vector, text);

						if (!scores.TryGetValue (position, out var previous) || previous.Score == null || score > previous.Score)
							scores[position] = (score, text);
					}, memory.Bodies, memory.BodyCapacity);
				}

				var summaries = page.Where (item => item.Value is IFolderEntry and IMessageListItem)
					.Select (item => (item.Key, Row: (IMessageListItem) item.Value))
					.Select (item => (item.Key, Summary (item.Row.Subject, item.Row.Preview)));

				Process (summaries, index, encode, cancellationToken, (position, text, vector) => {
					bool hasBody = scores.TryGetValue (position, out var previous);
					var score = prompt.Score (vector, text, summaryWithBody: hasBody);

					if (previous.Score == null || score >= previous.Score)
						scores[position] = (score, null);
				}, memory.Summaries);

				scored += scores.Count;

				foreach (var (position, value) in scores) {
					if (value.Score is not float score)
						continue;

					best.Enqueue (((IFolderEntry) page[position], value.Passage), (score, -position));

					if (best.Count > Limit)
						best.Dequeue ();
				}

				start += length;
				progress.Report (start);
			}

			cancellationToken.ThrowIfCancellationRequested ();

			// Only locate preview text for the shortlist, not every scored passage.
			var matches = new SemanticMatch[best.Count];

			while (best.TryDequeue (out var item, out var priority)) {
				var excerpt = item.Passage == null ? null : prompt.PassageExcerpt (item.Passage);

				matches[best.Count] = new SemanticMatch (-priority.ReversePosition, item.Row, priority.Score, excerpt);
			}

			return (matches, scored);
		}
	}
}
