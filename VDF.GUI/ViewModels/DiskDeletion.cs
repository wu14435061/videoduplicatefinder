// /*
//     Copyright (C) 2026 0x90d
//     This file is part of VideoDuplicateFinder
//     VideoDuplicateFinder is free software: you can redistribute it and/or modify
//     it under the terms of the GNU Affero General Public License as published by
//     the Free Software Foundation, either version 3 of the License, or
//     (at your option) any later version.
//     VideoDuplicateFinder is distributed in the hope that it will be useful,
//     but WITHOUT ANY WARRANTY without even the implied warranty of
//     MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
//     GNU Affero General Public License for more details.
//     You should have received a copy of the GNU Affero General Public License
//     along with VideoDuplicateFinder.  If not, see <http://www.gnu.org/licenses/>.
// */
//

using System;
using System.Linq;
using VDF.Core;
using VDF.Core.Utils;

namespace VDF.GUI.ViewModels {
	/// <summary>
	/// The per-file part of a delete-from-disk operation, extracted so the outcome
	/// decisions are unit-testable with fake file operations.
	/// </summary>
	internal static class DiskDeletion {
		internal static bool ExistsAndMatchesSnapshot(string path, FileEntry? snapshot) {
			if (!File.Exists(path))
				return false;
			if (snapshot == null)
				throw new InvalidOperationException($"'{path}' is not present in the scan database; refusing a stale delete request.");

			string fullPath = Path.GetFullPath(path);
			StringComparison pathComparison = CoreUtils.IsWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
			if (!string.Equals(fullPath, snapshot.Path, pathComparison))
				throw new InvalidOperationException($"The path for '{path}' no longer matches its database record; refusing deletion.");
			if (string.IsNullOrWhiteSpace(snapshot.OsHash))
				throw new InvalidOperationException($"'{path}' has no stored OsHash; rescan it before deleting so the file can be revalidated.");

			var before = new FileInfo(fullPath);
			long sizeBefore = before.Length;
			if (sizeBefore != snapshot.FileSize)
				throw new InvalidOperationException($"The size of '{path}' changed since it was scanned; refusing deletion.");
			string? currentHash = OsHashUtils.TryCompute(fullPath);
			var after = new FileInfo(fullPath);
			if (!after.Exists || after.Length != sizeBefore ||
				!string.Equals(currentHash, snapshot.OsHash, StringComparison.OrdinalIgnoreCase))
				throw new InvalidOperationException($"The OsHash or size of '{path}' changed since it was scanned; refusing deletion.");
			return true;
		}

		/// <summary>
		/// Chunk size for batched shell recycling. One whole-batch SHFileOperation kept
		/// the busy overlay at "0/N" for the entire operation (#849 report) - the shell
		/// call IS the deletion, and the counting loop only ran afterwards. Per-chunk
		/// operations keep most of the shell-batching win (one round-trip per chunk, not
		/// per file) while progress advances between chunks.
		/// </summary>
		internal const int RecycleChunkSize = 50;

		/// <summary>
		/// Runs the delete loop in chunks: per chunk, first the batched shell recycle of
		/// the chunk's still-existing files (when enabled), then per-file processing.
		/// Extracted so the sequencing - recycle and account chunk by chunk instead of
		/// recycling everything up front - is unit-testable.
		/// </summary>
		internal static void RunChunked<T>(IReadOnlyList<T> items, int chunkSize, bool batchedRecycle,
				Func<T, string> pathOf, Func<string, bool> fileExists,
				Action<IReadOnlyList<string>> recycleBatch, Action<T, bool> processOne) {
			foreach (T[] chunk in items.Chunk(chunkSize)) {
				HashSet<T>? recycled = null;
				if (batchedRecycle) {
					var existing = chunk.Where(t => fileExists(pathOf(t))).ToList();
					if (existing.Count > 0) {
						recycleBatch(existing.Select(pathOf).ToList());
						recycled = new HashSet<T>(existing);
					}
				}
				foreach (T item in chunk)
					processOne(item, recycled?.Contains(item) == true);
			}
		}
		internal enum Outcome {
			/// <summary>The file was deleted (or moved to trash) by this call and is verified gone.</summary>
			Deleted,
			/// <summary>The batched Windows recycle operation already moved this file to the bin.</summary>
			AlreadyRecycled,
			/// <summary>
			/// The file was not found on disk, so only its entry gets removed. Nothing was
			/// deleted; callers must surface this to the user, because for a whole batch it
			/// means an unavailable drive rather than an intended deletion.
			/// </summary>
			MissingEntryOnly,
		}

		/// <summary>Deletes one file from disk and verifies it is actually gone. Throws when it is not.</summary>
		internal static Outcome DeleteOne(string path, bool permanently, bool batchedRecycle, bool batchRecycled,
				Func<string, bool> fileExists, Action<string> deleteFile, Func<string, bool> moveToTrash) {
			if (!fileExists(path))
				return batchRecycled ? Outcome.AlreadyRecycled : Outcome.MissingEntryOnly;
			if (batchedRecycle)
				// The batch ran but this file is still there.
				throw new Exception("the shell did not move the file to the recycle bin");
			if (permanently)
				deleteFile(path);
			else if (!moveToTrash(path)) // Linux/macOS: system trash, fall back to permanent delete
				deleteFile(path);
			if (fileExists(path))
				throw new Exception("the delete call reported success but the file is still on disk");
			return Outcome.Deleted;
		}
	}
}
