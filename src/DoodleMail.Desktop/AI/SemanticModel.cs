// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.Tokenizers;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Identifies compatible query and document vectors. The revision covers the
	/// model, tokenizer, input preparation, pooling and normalization, not the
	/// language model used to interpret a question or summarize results.
	/// </summary>
	internal sealed record EmbeddingProfile
	{
		/// <summary>
		/// Defines a vector space for both memory and disk caches.
		/// </summary>
		internal EmbeddingProfile (string revision, int dimensions)
		{
			ArgumentException.ThrowIfNullOrWhiteSpace (revision);
			ArgumentOutOfRangeException.ThrowIfNegativeOrZero (dimensions);

			Revision = revision;
			Dimensions = dimensions;
		}

		/// <summary>
		/// Gets the identity of the encoder and its text preparation rules.
		/// </summary>
		internal string Revision { get; }

		/// <summary>
		/// Gets the number of components in a normalized vector.
		/// </summary>
		internal int Dimensions { get; }
	}

	/// <summary>
	/// Encodes queries and cached mail in the same vector space. The caller owns
	/// the session and may share it across background account scans.
	/// </summary>
	internal interface ISemanticEncoder : IDisposable
	{
		/// <summary>
		/// Gets the identity and width of vectors produced by this session.
		/// </summary>
		EmbeddingProfile Profile { get; }

		/// <summary>
		/// Encodes a search topic, including any query-specific preprocessing.
		/// </summary>
		float[] EncodeQuery (string topic) => Encode (topic);

		/// <summary>
		/// Returns a unit vector for a summary or body passage.
		/// </summary>
		float[] Encode (string text);

		/// <summary>
		/// Splits decoded body text into overlapping passages that fit this tokenizer.
		/// </summary>
		IEnumerable<string> Passages (string text, CancellationToken cancellationToken);
	}

	/// <summary>
	/// Installs and runs the English all-MiniLM-L6-v2 sentence encoder on the CPU.
	/// </summary>
	/// <remarks>
	/// Only installation uses the network. The tokenizer and graph are pinned together;
	/// verify the exact bytes passed to the runtime even when reopening an existing install.
	/// </remarks>
	internal sealed class SemanticModel : ISemanticEncoder
	{
		const string Source = "https://huggingface.co/Xenova/all-MiniLM-L6-v2/resolve/751bff37182d3f1213fa05d7196b954e230abad9/";

		/// <summary>
		/// Gets the number of components in each normalized sentence vector.
		/// </summary>
		internal const int Dimensions = 384;
		static readonly HttpClient downloads = new HttpClient (new HttpClientHandler { UseCookies = false });
		static readonly Artifact vocabulary = new Artifact ("vocab.txt", 231508, "07ECED375CEC144D27C900241F3E339478DEC958F92FDDBC551F295C992038A3");
		static readonly Artifact graph = new Artifact ("onnx/model_quantized.onnx", 22972370, "AFDB6F1A0E45B715D0BB9B11772F032C399BABD23BFC31FED1C170AFC848BDB1");
		readonly InferenceSession session;
		readonly BertTokenizer tokenizer;

		/// <summary>
		/// Identifies one file verified both at download and when reopening the local model package.
		/// </summary>
		/// <param name="Name">File path relative to the pinned model revision.</param>
		/// <param name="Size">Expected length in bytes within the package.</param>
		/// <param name="Digest">Expected SHA-256 digest in uppercase hexadecimal.</param>
		sealed record Artifact (string Name, int Size, string Digest)
		{
			/// <summary>
			/// Reads exactly one pinned artifact without trusting content length or file metadata.
			/// </summary>
			/// <param name="stream">The caller's stream, positioned at the first byte of this file and left open.</param>
			/// <param name="offset">Bytes preceding this file in the package, used only to calculate progress.</param>
			/// <param name="progress">Receives the percentage of the entire package read, or null to omit progress.</param>
			/// <param name="cancellationToken">Cancels pending reads.</param>
			/// <returns>The verified file bytes.</returns>
			internal async Task<byte[]> ReadAsync (Stream stream, int offset, IProgress<int>? progress, CancellationToken cancellationToken)
			{
				var bytes = new byte[Size];
				int read = 0, percent = -1;

				while (read < Size) {
					int count = await stream.ReadAsync (bytes.AsMemory (read), cancellationToken).ConfigureAwait (false);

					if (count == 0)
						throw new InvalidDataException ("The search model is incomplete. Download it again.");

					read += count;
					int current = (int) ((offset + read) * 100L / PackageSize);

					if (current != percent) {
						progress?.Report (current);
						percent = current;
					}
				}

				if (Convert.ToHexString (SHA256.HashData (bytes)) != Digest)
					throw new InvalidDataException ("The search model failed verification. Download it again.");

				return bytes;
			}

			/// <summary>
			/// Downloads a fixed public file, without including user or mailbox information.
			/// </summary>
			internal async Task<byte[]> DownloadAsync (HttpClient client, int offset, IProgress<int> progress, CancellationToken cancellationToken)
			{
				using var response = await client.GetAsync (Source + Name, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait (false);

				response.EnsureSuccessStatusCode ();

				using var stream = await response.Content.ReadAsStreamAsync (cancellationToken).ConfigureAwait (false);
				var bytes = await ReadAsync (stream, offset, progress, cancellationToken).ConfigureAwait (false);

				if (await stream.ReadAsync (new byte[1], cancellationToken).ConfigureAwait (false) != 0)
					throw new InvalidDataException ("Unexpected search model size.");

				return bytes;
			}
		}

		/// <summary>
		/// Gets the local model file, which can remain installed while search is disabled.
		/// </summary>
		internal static string FilePath { get; } = Path.Combine (Environment.GetFolderPath (Environment.SpecialFolder.LocalApplicationData),
			"DoodleMail", "Models", "all-MiniLM-L6-v2.bin");

		/// <summary>
		/// Gets whether the installed model may be used for search and background indexing.
		/// </summary>
		internal static bool SearchEnabled => Preferences.User.CanSearchByMeaning (File.Exists (FilePath));

		/// <summary>
		/// Identifies the graph, vocabulary and preprocessing used for cached summaries.
		/// Bump the revision when changing tokenization, pooling or input construction.
		/// </summary>
		internal static EmbeddingProfile MiniLM { get; } = new EmbeddingProfile ($"summary-v1:{graph.Digest}:{vocabulary.Digest}", Dimensions);

		/// <summary>
		/// Gets the pinned MiniLM vector space shared by foreground and background scans.
		/// </summary>
		public EmbeddingProfile Profile => MiniLM;

		/// <summary>
		/// Gets the combined download and installed size of the graph and tokenizer in bytes.
		/// </summary>
		internal static int PackageSize => vocabulary.Size + graph.Size;

		/// <summary>
		/// Identifies failures loading the native inference library or running the model.
		/// </summary>
		internal static bool IsRuntimeError (Exception error)
		{
			return error.GetBaseException () is OnnxRuntimeException or DllNotFoundException or BadImageFormatException or EntryPointNotFoundException;
		}

		/// <summary>
		/// Creates the tokenizer and native CPU session from a verified vocabulary and ONNX graph.
		/// </summary>
		SemanticModel (byte[] vocab, byte[] model)
		{
			using var input = new MemoryStream (vocab, writable: false);
			var options = new BertOptions { LowerCaseBeforeTokenization = true, RemoveNonSpacingMarks = true };

			tokenizer = BertTokenizer.Create (input, options);
			OrtEnv.Instance ().DisableTelemetryEvents ();

			using var settings = new SessionOptions { IntraOpNumThreads = Math.Clamp (Environment.ProcessorCount / 2, 1, 4) };

			session = new InferenceSession (model, settings);
		}

		/// <summary>
		/// Downloads, verifies and tries the encoder before publishing a complete installation.
		/// </summary>
		/// <remarks>
		/// Call on a worker thread. Cancellation before the final rename leaves any prior install
		/// intact. The caller owns any supplied HTTP client.
		/// </remarks>
		internal static async Task InstallAsync (string path, IProgress<int> progress, CancellationToken cancellationToken, HttpClient? client = null)
		{
			var vocab = await vocabulary.DownloadAsync (client ?? downloads, 0, progress, cancellationToken).ConfigureAwait (false);
			var model = await graph.DownloadAsync (client ?? downloads, vocabulary.Size, progress, cancellationToken).ConfigureAwait (false);
			var temporary = path + "." + Guid.NewGuid ().ToString ("N") + ".tmp";

			cancellationToken.ThrowIfCancellationRequested ();

			using (var encoder = new SemanticModel (vocab, model))
				encoder.Encode ("Search mail");

			// Store both files in one atomic unit: fixed-length vocabulary followed by the ONNX graph.
			Directory.CreateDirectory (Path.GetDirectoryName (path)!);

			try {
				using (var output = new FileStream (temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
					await output.WriteAsync (vocab, cancellationToken).ConfigureAwait (false);
					await output.WriteAsync (model, cancellationToken).ConfigureAwait (false);
				}

				cancellationToken.ThrowIfCancellationRequested ();

				File.Move (temporary, path, true);
			} finally {
				File.Delete (temporary);
			}
		}

		/// <summary>
		/// Opens a verified encoder for one local search. The caller disposes the session.
		/// </summary>
		internal static async Task<ISemanticEncoder> OpenAsync (string path, CancellationToken cancellationToken)
		{
			using var stream = File.OpenRead (path);

			if (stream.Length != PackageSize)
				throw new InvalidDataException ("Remove the incomplete search model in Settings and download it again.");

			var vocab = await vocabulary.ReadAsync (stream, 0, null, cancellationToken).ConfigureAwait (false);
			var model = await graph.ReadAsync (stream, vocabulary.Size, null, cancellationToken).ConfigureAwait (false);

			cancellationToken.ThrowIfCancellationRequested ();

			return new SemanticModel (vocab, model);
		}

		/// <summary>
		/// Splits decoded text into overlapping passages that fit the model, leaving room
		/// for the start and end tokens. Choose boundaries in the original text since
		/// the tokenizer's normalized offsets can differ after removing accents.
		/// </summary>
		public IEnumerable<string> Passages (string text, CancellationToken cancellationToken)
		{
			for (int start = 0; start < text.Length;) {
				int length = Math.Min (1200, text.Length - start);
				int end;

				cancellationToken.ThrowIfCancellationRequested ();

				do {
					end = start + length;

					if (end < text.Length) {
						int space = text.AsSpan (start, length).LastIndexOfAny (" \t\r\n");

						if (space > length / 2)
							end = start + space;
						else if (char.IsLowSurrogate (text[end]))
							end--;
					}

					length /= 2;
				} while (tokenizer.CountTokens (text.AsSpan (start, end - start)) > 254);

				var passage = text[start..end].Trim ();

				if (passage.Length > 0)
					yield return passage;

				if (end == text.Length)
					break;

				start = end - Math.Min (96, (end - start) / 4);

				if (char.IsLowSurrogate (text[start]))
					start++;

				int boundary = text.AsSpan (start, end - start).IndexOfAny (" \t\r\n");

				if (boundary >= 0)
					start += boundary + 1;
			}
		}

		/// <summary>
		/// Encodes one sentence as a unit vector using the model's 256-token limit and mean pooling.
		/// </summary>
		public float[] Encode (string text)
		{
			var tokens = tokenizer.EncodeToIds (text, 256, true, out _, out _);
			long[] shape = [1, tokens.Count];
			using var ids = OrtValue.CreateTensorValueFromMemory (tokens.Select (id => (long) id).ToArray (), shape);
			using var mask = OrtValue.CreateTensorValueFromMemory (Enumerable.Repeat (1L, tokens.Count).ToArray (), shape);
			using var types = OrtValue.CreateTensorValueFromMemory (new long[tokens.Count], shape);
			using var run = new RunOptions ();
			using var output = session.Run (run, ["input_ids", "attention_mask", "token_type_ids"], [ids, mask, types], ["last_hidden_state"]);
			var values = output[0].GetTensorDataAsSpan<float> ();
			var vector = new float[Dimensions];

			if (values.Length != tokens.Count * Dimensions)
				throw new InvalidDataException ("Unexpected search model output size.");

			// There is no padding for a single sentence. Unit normalization cancels the mean's divisor.
			for (int i = 0; i < values.Length; i += Dimensions) {
				for (int j = 0; j < Dimensions; j++)
					vector[j] += values[i + j];
			}

			float norm = MathF.Sqrt (vector.Sum (v => v * v));

			if (!float.IsFinite (norm) || norm == 0)
				throw new InvalidDataException ("The search model returned an invalid embedding.");

			for (int i = 0; i < Dimensions; i++)
				vector[i] /= norm;

			return vector;
		}

		/// <summary>
		/// Releases native CPU inference resources. The installed model remains on disk.
		/// </summary>
		public void Dispose ()
		{
			session.Dispose ();
		}
	}
}
