// SPDX-License-Identifier: GPL-3.0-only

using System.Buffers.Binary;
using System.IO;
using Microsoft.Data.Sqlite;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Controls persistence, not which locally available text can be searched.
	/// </summary>
	internal enum SemanticStorage
	{
		/// <summary>
		/// Reuse vectors in memory without maintaining a search database on disk.
		/// </summary>
		Memory,

		/// <summary>
		/// Persist vectors for subjects and previews, but not for body passages.
		/// </summary>
		Summaries,

		/// <summary>
		/// Persist summary and body passage vectors in separate databases.
		/// </summary>
		Passages
	}

	/// <summary>
	/// Stores normalized vectors by text digest in an opt-in summary or passage database.
	/// </summary>
	/// <remarks>
	/// Only Enable creates the file. Reads and writes close their connections between pages
	/// so removal never waits for inference. No query, message text or membership is stored.
	/// </remarks>
	internal sealed class SemanticIndex
	{
		static readonly Lock gate = new Lock ();
		static readonly SemaphoreSlim inference = new SemaphoreSlim (1, 1);
		static readonly string root = Path.Combine (Environment.GetFolderPath (Environment.SpecialFolder.LocalApplicationData),
			"DoodleMail", "SemanticIndex");
		readonly string path;
		readonly string revision;
		readonly int bits;

		/// <summary>
		/// Selects an account and storage precision without creating any files.
		/// </summary>
		/// <param name="directory">The directory containing the per-account indexes.</param>
		/// <param name="account">The IMAP account ID, or null for the shared local archive.</param>
		/// <param name="bits">Bits per stored vector component: 8, 16 or 32.</param>
		/// <param name="profile">The encoder's vector space, or null to use MiniLM.</param>
		internal SemanticIndex (string directory, Guid? account, int bits = 8, EmbeddingProfile? profile = null) :
			this (Path.Combine (directory, (account?.ToString ("N") ?? "local") + ".db"), bits, profile ?? SemanticModel.MiniLM)
		{
		}

		/// <summary>
		/// Binds one summary or passage database to the encoder revision and storage precision.
		/// </summary>
		SemanticIndex (string path, int bits, EmbeddingProfile profile)
		{
			if (bits is not (8 or 16 or 32))
				throw new ArgumentOutOfRangeException (nameof (bits));

			this.path = path;
			Profile = profile;
			// Keep the original MiniLM key so existing installations need no rebuild.
			revision = profile == SemanticModel.MiniLM ? $"{profile.Revision}:{bits}" : $"v2:{bits}:{profile.Dimensions}:{profile.Revision}";
			this.bits = bits;
		}

		/// <summary>
		/// Gets the vector space used for both summaries and passages.
		/// </summary>
		internal EmbeddingProfile Profile { get; }

		/// <summary>
		/// Selects a remote account's index, or the shared Local Folders index for null.
		/// </summary>
		internal static SemanticIndex ForAccount (Guid? account, EmbeddingProfile? profile = null)
		{
			return new SemanticIndex (root, account, profile: profile);
		}

		/// <summary>
		/// Gets whether the user has enabled persistent storage for this account.
		/// </summary>
		internal bool Enabled => File.Exists (path);

		/// <summary>
		/// Gets the separate passage database so removing body data preserves summary vectors.
		/// </summary>
		internal SemanticIndex Bodies => new SemanticIndex (Path.ChangeExtension (path, "body.db"), bits, Profile);

		/// <summary>
		/// Gets or changes persistence for an account. Existing summary indexes never opt into
		/// storing body passages. Cancel active writers before reducing the storage level.
		/// </summary>
		internal SemanticStorage Storage {
			get => !Enabled ? SemanticStorage.Memory : Bodies.Enabled ? SemanticStorage.Passages : SemanticStorage.Summaries;
			set {
				lock (gate) {
					switch (value) {
					case SemanticStorage.Memory:
						Bodies.Remove ();
						Remove ();
						break;
					case SemanticStorage.Summaries:
						Bodies.Remove ();
						Enable ();
						break;
					case SemanticStorage.Passages:
						Enable ();
						Bodies.Enable ();
						break;
					default:
						throw new ArgumentOutOfRangeException (nameof (value));
					}
				}
			}
		}

		/// <summary>
		/// Gets the size of the closed database in bytes, including SQLite overhead.
		/// </summary>
		internal long Size {
			get {
				lock (gate) {
					var file = new FileInfo (path);

					return file.Exists ? file.Length : 0;
				}
			}
		}

		/// <summary>
		/// Creates an empty index. The first batch initializes its schema.
		/// </summary>
		internal void Enable ()
		{
			lock (gate) {
				Directory.CreateDirectory (Path.GetDirectoryName (path)!);
				using var file = File.Open (path, FileMode.OpenOrCreate, FileAccess.Write);
			}
		}

		/// <summary>
		/// Disables persistence and deletes the database and any interrupted rollback journal.
		/// </summary>
		internal void Remove ()
		{
			lock (gate) {
				try {
					File.Delete (path);
					File.Delete (path + "-journal");
				} catch (DirectoryNotFoundException) {
					// No search index has been enabled on this computer.
				}
			}
		}

		/// <summary>
		/// Removes all local search indexes, including those for accounts no longer listed.
		/// </summary>
		internal static void RemoveAll (string? directory = null)
		{
			lock (gate) {
				string[] files;

				try {
					files = Directory.GetFiles (directory ?? root, "*.db*");
				} catch (DirectoryNotFoundException) {
					return;
				}

				foreach (var file in files) {
					var id = Path.GetFileNameWithoutExtension (file);

					if (Path.GetExtension (file) is not (".db" or ".db-journal"))
						continue;

					if (id.EndsWith (".body", StringComparison.Ordinal))
						id = Path.GetFileNameWithoutExtension (id);

					if (id == "local" || Guid.TryParseExact (id, "N", out _))
						File.Delete (file);
				}
			}
		}

		/// <summary>
		/// Opens an existing index without recreating a file removed in Settings.
		/// The caller disposes the unpooled connection.
		/// </summary>
		SqliteConnection Open ()
		{
			var db = new SqliteConnection (new SqliteConnectionStringBuilder {
				DataSource = path, Mode = SqliteOpenMode.ReadWrite, Pooling = false
			}.ToString ());

			try {
				db.Open ();
				return db;
			} catch {
				db.Dispose ();
				throw;
			}
		}

		/// <summary>
		/// Only the encoder owner may replace an incompatible index. A concurrent
		/// reader must not invalidate a batch that is still being encoded.
		/// </summary>
		bool CheckRevision (SqliteConnection db, bool allowReset)
		{
			using var cmd = db.CreateCommand ();

			cmd.CommandText = """
				CREATE TABLE IF NOT EXISTS model (revision TEXT NOT NULL);
				CREATE TABLE IF NOT EXISTS embeddings (digest BLOB PRIMARY KEY, vector BLOB NOT NULL);
				SELECT revision FROM model
				""";
			if (cmd.ExecuteScalar () as string == revision)
				return true;

			if (!allowReset)
				return false;

			using var transaction = db.BeginTransaction ();

			cmd.Transaction = transaction;
			cmd.CommandText = "DELETE FROM embeddings; DELETE FROM model; INSERT INTO model VALUES ($revision)";
			cmd.Parameters.AddWithValue ("$revision", revision);
			cmd.ExecuteNonQuery ();
			transaction.Commit ();
			return true;
		}

		/// <summary>
		/// Encodes a unit vector at the selected precision. Eight-bit storage scales
		/// each vector by its largest absolute component.
		/// </summary>
		byte[] Pack (float[] vector)
		{
			if (vector.Length != Profile.Dimensions)
				throw new InvalidDataException ("Unexpected embedding dimensions.");

			var bytes = new byte[vector.Length * (bits / 8)];
			float peak = 0;

			if (bits == 8) {
				foreach (float value in vector)
					peak = Math.Max (peak, Math.Abs (value));

				if (!float.IsFinite (peak) || peak == 0)
					throw new InvalidDataException ("Invalid embedding.");
			}

			for (int i = 0; i < vector.Length; i++) {
				if (bits == 8)
					bytes[i] = (byte) (128 + MathF.Round (127 * vector[i] / peak));
				else if (bits == 16)
					BinaryPrimitives.WriteHalfLittleEndian (bytes.AsSpan (i * 2), (Half) vector[i]);
				else
					BinaryPrimitives.WriteSingleLittleEndian (bytes.AsSpan (i * 4), vector[i]);
			}

			return bytes;
		}

		/// <summary>
		/// Decodes a stored vector and restores unit length after reduced-precision storage.
		/// </summary>
		float[] Unpack (byte[] bytes)
		{
			if (bytes.Length != Profile.Dimensions * (bits / 8))
				throw new InvalidDataException ("Unexpected search index vector size. Remove the index in Settings.");

			var vector = new float[Profile.Dimensions];
			float squared = 0;

			for (int i = 0; i < vector.Length; i++) {
				vector[i] = bits switch {
					8 => bytes[i] - 128,
					16 => (float) BinaryPrimitives.ReadHalfLittleEndian (bytes.AsSpan (i * 2)),
					_ => BinaryPrimitives.ReadSingleLittleEndian (bytes.AsSpan (i * 4))
				};
				squared += vector[i] * vector[i];
			}

			if (!float.IsFinite (squared) || squared == 0)
				throw new InvalidDataException ("Invalid search index vector. Remove the index in Settings.");

			// Unit normalization cancels the per-vector scale used for signed 8-bit storage.
			if (bits != 32) {
				float norm = MathF.Sqrt (squared);

				for (int i = 0; i < vector.Length; i++)
					vector[i] /= norm;
			}

			return vector;
		}

		/// <summary>
		/// Resolves one page of distinct summaries or passages. Only missing texts enter the encoder.
		/// </summary>
		/// <remarks>
		/// Each completed page commits independently. Score the stored representation even
		/// on the first search so reopening an index cannot change its ordering.
		/// </remarks>
		/// <param name="summaries">Summary or passage text keyed by the hexadecimal SHA-256 digest of its UTF-8 bytes.</param>
		/// <param name="encode">Encodes missing text in this index's vector space.</param>
		/// <param name="cancellationToken">Cancels waiting for the encoder or processing the batch.</param>
		/// <returns>Normalized vectors keyed by the supplied digests.</returns>
		internal Dictionary<string, float[]> Resolve (Dictionary<string, string> summaries, Func<string, float[]> encode, CancellationToken cancellationToken)
		{
			if (!inference.Wait (0, cancellationToken)) {
				// A warm search needs no encoder. On a miss, reread after waiting
				// because the current owner may be producing the very same vectors.
				var cached = ReadBatch (summaries, false, cancellationToken);

				if (cached.Count == summaries.Count)
					return cached;

				inference.Wait (cancellationToken);
			}

			try {
				return ResolveBatch (summaries, encode, cancellationToken);
			} finally {
				inference.Release ();
			}
		}

		/// <summary>
		/// Reads committed vectors without waiting for an in-progress model invocation.
		/// </summary>
		Dictionary<string, float[]> ReadBatch (Dictionary<string, string> summaries, bool allowReset, CancellationToken cancellationToken)
		{
			var vectors = new Dictionary<string, float[]> ();

			lock (gate) {
				cancellationToken.ThrowIfCancellationRequested ();
				using var db = Open ();
				using var read = db.CreateCommand ();
				var key = read.Parameters.Add ("$key", SqliteType.Blob);

				if (!CheckRevision (db, allowReset))
					return vectors;

				using var snapshot = db.BeginTransaction (deferred: true);

				read.Transaction = snapshot;
				read.CommandText = "SELECT vector FROM embeddings WHERE digest=$key";

				foreach (var digest in summaries.Keys) {
					cancellationToken.ThrowIfCancellationRequested ();
					key.Value = Convert.FromHexString (digest);
					if (read.ExecuteScalar () is byte[] bytes)
						vectors.Add (digest, Unpack (bytes));
				}
			}

			return vectors;
		}

		/// <summary>
		/// Releases the database during inference and verifies the revision again
		/// before committing all missing vectors in one transaction.
		/// </summary>
		Dictionary<string, float[]> ResolveBatch (Dictionary<string, string> summaries, Func<string, float[]> encode, CancellationToken cancellationToken)
		{
			var vectors = ReadBatch (summaries, true, cancellationToken);

			if (vectors.Count == summaries.Count)
				return vectors;

			var pending = new Dictionary<string, byte[]> ();

			foreach (var (digest, text) in summaries) {
				cancellationToken.ThrowIfCancellationRequested ();
				if (vectors.ContainsKey (digest))
					continue;

				var bytes = Pack (encode (text));

				pending.Add (digest, bytes);
				vectors.Add (digest, Unpack (bytes));
			}

			lock (gate) {
				cancellationToken.ThrowIfCancellationRequested ();
				using var db = Open ();
				using var transaction = db.BeginTransaction ();
				using var write = db.CreateCommand ();

				write.Transaction = transaction;
				write.CommandText = "SELECT revision FROM model";
				if (write.ExecuteScalar () as string != revision)
					throw new InvalidDataException ("The search index changed during the search. Search again.");

				var key = write.Parameters.Add ("$key", SqliteType.Blob);
				var vector = write.Parameters.Add ("$vector", SqliteType.Blob);

				write.CommandText = "INSERT INTO embeddings VALUES ($key,$vector) ON CONFLICT(digest) DO NOTHING";
				foreach (var (digest, bytes) in pending) {
					cancellationToken.ThrowIfCancellationRequested ();
					key.Value = Convert.FromHexString (digest);
					vector.Value = bytes;
					write.ExecuteNonQuery ();
				}

				cancellationToken.ThrowIfCancellationRequested ();
				transaction.Commit ();
			}

			return vectors;
		}
	}
}
