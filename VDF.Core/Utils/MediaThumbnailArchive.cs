using System.Collections.Concurrent;
using System.Linq;
using System.Text;

namespace VDF.Core.Utils {
	/// <summary>Persistent, append-only thumbnail storage beside the scan database.</summary>
	public sealed class MediaThumbnailArchive {
		static ReadOnlySpan<byte> IndexMagic => "VDFTH001"u8;
		const int MaxIndexEntries = 10_000_000;
		static readonly ConcurrentDictionary<string, Store> Stores = new(
			CoreUtils.IsWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

		readonly Store store;

		sealed record IndexEntry(long Offset, int Length, string SourcePath);

		sealed class Store {
			internal readonly object Gate = new();
			internal readonly string Folder;
			internal readonly string PackPath;
			internal readonly string IndexPath;
			internal readonly Dictionary<string, IndexEntry> Entries;

			internal Store(string databaseFolder) {
				Folder = Path.Combine(databaseFolder, "thumbnails");
				Directory.CreateDirectory(Folder);
				PackPath = Path.Combine(Folder, "thumbs.pack");
				IndexPath = Path.Combine(Folder, "thumbs.idx");
				Entries = LoadIndex();
			}

			Dictionary<string, IndexEntry> LoadIndex() {
				if (!File.Exists(IndexPath))
					return new(StringComparer.Ordinal);
				try {
					using var stream = new FileStream(IndexPath, FileMode.Open, FileAccess.Read, FileShare.Read);
					using var reader = new BinaryReader(stream, Encoding.UTF8);
					if (!reader.ReadBytes(IndexMagic.Length).AsSpan().SequenceEqual(IndexMagic))
						throw new InvalidDataException("Invalid thumbnail index signature.");
					int count = reader.ReadInt32();
					if (count < 0 || count > MaxIndexEntries)
						throw new InvalidDataException($"Implausible thumbnail index entry count: {count}.");
					var entries = new Dictionary<string, IndexEntry>(count, StringComparer.Ordinal);
					long packLength = File.Exists(PackPath) ? new FileInfo(PackPath).Length : 0;
					int invalidEntries = 0;
					for (int i = 0; i < count; i++) {
						string key = reader.ReadString();
						long offset = reader.ReadInt64();
						int length = reader.ReadInt32();
						string sourcePath = reader.ReadString();
						if (offset < 0 || length <= 0 || offset > packLength - length) {
							invalidEntries++;
							continue;
						}
						entries[key] = new IndexEntry(offset, length, sourcePath);
					}
					if (stream.Position != stream.Length)
						throw new InvalidDataException("Unexpected trailing data in thumbnail index.");
					if (invalidEntries > 0)
						Logger.Instance.Warn($"Skipped {invalidEntries:N0} thumbnail index record(s) whose pack data is missing or truncated.");
					return entries;
				}
				catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException) {
					Logger.Instance.Error($"Persistent thumbnail index could not be read from '{IndexPath}': {ex}");
					throw new InvalidDataException($"Persistent thumbnail index is corrupt: {IndexPath}", ex);
				}
			}

			internal void SaveIndex() {
				string tempPath = IndexPath + ".tmp";
				using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
				using (var writer = new BinaryWriter(stream, Encoding.UTF8)) {
					writer.Write(IndexMagic);
					writer.Write(Entries.Count);
					foreach (var pair in Entries) {
						writer.Write(pair.Key);
						writer.Write(pair.Value.Offset);
						writer.Write(pair.Value.Length);
						writer.Write(pair.Value.SourcePath);
					}
					writer.Flush();
					stream.Flush(flushToDisk: true);
				}
				File.Move(tempPath, IndexPath, overwrite: true);
			}
		}

		MediaThumbnailArchive(Store store) => this.store = store;

		public static MediaThumbnailArchive Open(string? customDatabaseFolder = null) {
			string databaseFolder = Path.GetFullPath(CoreUtils.ResolveDatabaseFolder(customDatabaseFolder));
			return new MediaThumbnailArchive(Stores.GetOrAdd(databaseFolder, static folder => new Store(folder)));
		}

		internal static void ForgetOpenStore(string databaseFolder) =>
			Stores.TryRemove(Path.GetFullPath(databaseFolder), out _);

		/// <summary>
		/// The archive key reuses thumbnails only when the existing size + OsHash fingerprint
		/// matches. Entries without an OsHash stay path-specific; no media-content hash is added.
		/// </summary>
		public static string BuildKey(FileEntry entry, int frameCount, int width, int quality) {
			string identity = !string.IsNullOrWhiteSpace(entry.OsHash)
				? $"oshash:{entry.FileSize}:{entry.OsHash}"
				: $"path:{entry.Path}:{entry.FileSize}:{entry.DateModified.Ticks}";
			return $"{identity}|n={frameCount}|w={width}|q={quality}";
		}

		public bool Contains(FileEntry entry, int frameCount, int width, int quality) {
			string key = BuildKey(entry, frameCount, width, quality);
			lock (store.Gate)
				return store.Entries.ContainsKey(key);
		}

		public bool TryGet(FileEntry entry, int frameCount, int width, int quality,
			out byte[][] frames, out string? sourcePath) {
			string key = BuildKey(entry, frameCount, width, quality);
			IndexEntry? indexed;
			lock (store.Gate)
				store.Entries.TryGetValue(key, out indexed);
			if (indexed == null) {
				frames = Array.Empty<byte[]>();
				sourcePath = null;
				return false;
			}

			try {
				using var stream = new FileStream(store.PackPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
				stream.Position = indexed.Offset;
				using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
				long payloadEnd = indexed.Offset + indexed.Length;
				int count = reader.ReadInt32();
				if (count <= 0 || count > 100)
					throw new InvalidDataException($"Invalid archived thumbnail count: {count}.");
				var loaded = new byte[count][];
				for (int i = 0; i < count; i++) {
					int length = reader.ReadInt32();
					if (length <= 0 || stream.Position > payloadEnd - length)
						throw new InvalidDataException($"Invalid archived thumbnail length: {length}.");
					loaded[i] = reader.ReadBytes(length);
					if (loaded[i].Length != length)
						throw new EndOfStreamException("Archived thumbnail is truncated.");
				}
				if (stream.Position != payloadEnd)
					throw new InvalidDataException("Archived thumbnail payload has unexpected trailing data.");
				frames = loaded;
				sourcePath = indexed.SourcePath;
				return true;
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException) {
				Logger.Instance.Warn($"Persistent thumbnail entry could not be read for '{entry.Path}': {ex.Message}");
				frames = Array.Empty<byte[]>();
				sourcePath = indexed.SourcePath;
				return false;
			}
		}

		public bool TryStore(FileEntry entry, int frameCount, int width, int quality, IReadOnlyList<byte[]> frames) {
			if (frameCount <= 0 || frames.Count != frameCount || frames.Any(frame => frame.Length == 0))
				return false;
			string key = BuildKey(entry, frameCount, width, quality);
			using var payload = new MemoryStream();
			using (var writer = new BinaryWriter(payload, Encoding.UTF8, leaveOpen: true)) {
				writer.Write(frames.Count);
				foreach (byte[] frame in frames) {
					writer.Write(frame.Length);
					writer.Write(frame);
				}
			}

			lock (store.Gate) {
				if (store.Entries.ContainsKey(key))
					return false;
				using var pack = new FileStream(store.PackPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read);
				pack.Seek(0, SeekOrigin.End);
				long offset = pack.Position;
				payload.Position = 0;
				payload.CopyTo(pack);
				pack.Flush(flushToDisk: true);
				store.Entries.Add(key, new IndexEntry(offset, checked((int)payload.Length), entry.Path));
				try {
					store.SaveIndex();
				}
				catch {
					store.Entries.Remove(key);
					throw;
				}
				return true;
			}
		}
	}
}
