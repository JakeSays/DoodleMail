// SPDX-License-Identifier: GPL-3.0-only

using MailKit;
using MimeKit;
using MimeKit.Utils;

namespace DoodleMail.Storage {
	/// <summary>
	/// Identifies the files a reader can save separately, using only MIME structure and headers.
	/// </summary>
	/// <remarks>
	/// Attached messages and attached multiparts are single files. Names come from the message,
	/// never from the fallback filenames suggested when saving unnamed attachments.
	/// </remarks>
	public static class VisibleAttachments
	{
		enum Role { Body, Attachment, Ignore }

		static Role Classify (ContentType type, ContentDisposition? disposition, ContentType? parent, int index,
			bool resource, ref bool foundBody, out string? name)
		{
			name = string.IsNullOrWhiteSpace (disposition?.FileName) ? type.Name : disposition.FileName;
			name = string.IsNullOrWhiteSpace (name) ? null : name.Trim ();

			if (resource || parent?.IsMimeType ("multipart", "encrypted") == true ||
				(index == 1 && parent?.IsMimeType ("multipart", "signed") == true))
				return Role.Ignore;

			if (disposition?.IsAttachment == true || type.IsMimeType ("message", "rfc822") || type.IsMimeType ("message", "global"))
				return Role.Attachment;

			// The reader selects the first renderable body, but every alternative represents that body.
			if (!foundBody && (type.IsMimeType ("text", "plain") || type.IsMimeType ("text", "html"))) {
				foundBody = true;
				return Role.Body;
			}

			if (parent?.IsMimeType ("multipart", "alternative") == true || parent?.IsMimeType ("multipart", "related") == true)
				return Role.Body;

			if (name != null || (parent?.IsMimeType ("multipart", "mixed") == true &&
				!type.IsMimeType ("text", "*") && !type.IsMimeType ("multipart", "*") && !type.IsMimeType ("message", "*")))
				return Role.Attachment;

			return Role.Body;
		}

		/// <summary>
		/// Enumerates visible attachments and their original MimeIterator paths in message order.
		/// </summary>
		/// <remarks>
		/// The caller owns the message and any backing stream. No content is decoded.
		/// </remarks>
		/// <returns>The borrowed part, its declared filename or null, and its path within this message.</returns>
		public static IEnumerable<(MimeEntity Part, string? FileName, string Path)> Enumerate (MimeMessage message, CancellationToken cancellationToken)
		{
			return Walk (message, Role.Attachment, cancellationToken);
		}

		/// <summary>
		/// Enumerates searchable text outside attachment and embedded resource subtrees.
		/// The caller keeps the message and its backing stream open during enumeration.
		/// </summary>
		public static IEnumerable<TextPart> BodyText (MimeMessage message, CancellationToken cancellationToken)
		{
			return Walk (message, Role.Body, cancellationToken).Select (item => item.Part).OfType<TextPart> ();
		}

		static IEnumerable<(MimeEntity Part, string? FileName, string Path)> Walk (MimeMessage message, Role target, CancellationToken cancellationToken)
		{
			using var iter = new MimeIterator (message);
			Dictionary<Multipart, int>? roots = null;
			bool foundBody = false;

			while (iter.MoveNext ()) {
				cancellationToken.ThrowIfCancellationRequested ();

				var part = iter.Current;
				bool resource = iter.Parent is Multipart parent && roots != null && roots.TryGetValue (parent, out int root) && iter.Index != root;
				var role = Classify (part.ContentType, part.ContentDisposition, iter.Parent?.ContentType, iter.Index, resource, ref foundBody, out var name);

				if (role != Role.Body || part is MessagePart)
					iter.SkipChildren ();
				else if (part is Multipart related && part.ContentType.IsMimeType ("multipart", "related"))
					(roots ??= [])[related] = RelatedRoot (related.ContentType, related.Select (child => (child.ContentType, child.ContentId)));

				if (role == target)
					yield return (part, name, role == Role.Attachment ? iter.PathSpecifier : string.Empty);
			}
		}

		static int RelatedRoot (ContentType related, IEnumerable<(ContentType Type, string? ContentId)> children)
		{
			var start = related.Parameters["start"];
			var id = start == null ? null : MimeUtils.EnumerateReferences (start).FirstOrDefault () ?? start.Trim ('<', '>');
			var type = related.Parameters["type"];
			int index = 0;

			if (id == null && type == null)
				return 0;

			foreach (var child in children) {
				if (id != null ? child.ContentId?.Trim ('<', '>') == id : child.Type.MimeType.Equals (type, StringComparison.OrdinalIgnoreCase))
					return index;

				index++;
			}

			return 0;
		}

		/// <summary>
		/// Enumerates one declared filename per visible attachment in an IMAP BODYSTRUCTURE.
		/// </summary>
		/// <remarks>
		/// A null entry counts for attachment presence but cannot match a name or extension.
		/// Callers must distinguish missing structure from an empty result before negating a test.
		/// </remarks>
		public static IEnumerable<string?> Names (BodyPart body)
		{
			return Walk (body, Role.Attachment, default).Select (item => item.FileName);
		}

		/// <summary>
		/// Enumerates searchable text sections from IMAP structure without opening or fetching them.
		/// </summary>
		public static IEnumerable<BodyPartText> BodyText (BodyPart body, CancellationToken cancellationToken)
		{
			return Walk (body, Role.Body, cancellationToken).Select (item => item.Part).OfType<BodyPartText> ();
		}

		static IEnumerable<(BodyPart Part, string? FileName)> Walk (BodyPart body, Role target, CancellationToken cancellationToken)
		{
			using var iter = new BodyPartIterator (body);
			Dictionary<BodyPartMultipart, int>? roots = null;
			bool foundBody = false;

			while (iter.MoveNext ()) {
				cancellationToken.ThrowIfCancellationRequested ();

				var part = iter.Current;
				var disposition = part is BodyPartBasic basic ? basic.ContentDisposition : ((BodyPartMultipart) part).ContentDisposition;
				bool resource = iter.Parent is BodyPartMultipart parent && roots != null && roots.TryGetValue (parent, out int root) && iter.Index != root;
				var role = Classify (part.ContentType, disposition, iter.Parent?.ContentType, iter.Index, resource, ref foundBody, out var name);

				if (role != Role.Body || part is BodyPartMessage)
					iter.SkipChildren ();
				else if (part is BodyPartMultipart related && part.ContentType.IsMimeType ("multipart", "related"))
					(roots ??= [])[related] = RelatedRoot (related.ContentType, related.BodyParts.Select (child => (child.ContentType, (child as BodyPartBasic)?.ContentId)));

				if (role == target)
					yield return (part, name);
			}
		}
	}
}
