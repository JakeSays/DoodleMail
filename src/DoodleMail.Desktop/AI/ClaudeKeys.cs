// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Keeps Claude API keys outside preferences, bound to a unique selection even when the model stays the same.
	/// </summary>
	internal sealed class ClaudeKeys
	{
		readonly string directory;

		/// <summary>
		/// Gets the local key store without opening a file or unlocking the keyring.
		/// </summary>
		internal static ClaudeKeys Shared { get; } = new ClaudeKeys (
			Path.Combine (Environment.GetFolderPath (Environment.SpecialFolder.LocalApplicationData), "DoodleMail"));

		/// <summary>
		/// Selects the directory for this installation's protected keys.
		/// </summary>
		internal ClaudeKeys (string directory)
		{
			this.directory = directory;
		}

		string FileName (Guid id) => Path.Combine (directory, $"scout-claude-{id:N}.dat");

		/// <summary>
		/// Checks for a saved key without decrypting it.
		/// </summary>
		internal bool Exists (Guid id) => File.Exists (FileName (id));

		/// <summary>
		/// Opens only the key bound to the selected Scout connection.
		/// </summary>
		internal string Read (Guid id)
		{
			var data = CredentialProtection.Unprotect (File.ReadAllBytes (FileName (id)), id.ToByteArray ());

			try {
				return Encoding.UTF8.GetString (data);
			} finally {
				CryptographicOperations.ZeroMemory (data);
			}
		}

		/// <summary>
		/// Writes a fresh protected key before saving its identifier. A failed save leaves the previous key intact.
		/// </summary>
		internal void Save (Guid id, string key, Action savePreferences)
		{
			var path = FileName (id);
			var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };

			if (!OperatingSystem.IsWindows ())
				options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

			Directory.CreateDirectory (directory);

			var file = new FileStream (path, options);

			try {
				using (file) {
					var data = Encoding.UTF8.GetBytes (key);

					try {
						file.Write (CredentialProtection.Protect (data, id.ToByteArray ()));
						file.Flush (true);
					} finally {
						CryptographicOperations.ZeroMemory (data);
					}
				}

				savePreferences ();
			} catch {
				File.Delete (path);
				throw;
			}
		}

		/// <summary>
		/// Removes a superseded key after the replacement preferences have been committed.
		/// </summary>
		internal void Remove (Guid id) => File.Delete (FileName (id));
	}
}
