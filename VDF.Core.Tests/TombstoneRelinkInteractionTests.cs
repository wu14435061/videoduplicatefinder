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

using VDF.Core.Utils;

namespace VDF.Core.Tests;

/// <summary>
/// Same-folder renames can reuse analysis. Cross-folder matches keep both paths.
/// </summary>
[Collection("DatabaseUtils")] // DatabaseUtils is static — serialize with other classes touching it
public class TombstoneRelinkInteractionTests : IDisposable {
	readonly string _dir;

	public TombstoneRelinkInteractionTests() {
		_dir = Path.Combine(Path.GetTempPath(), $"vdf-relink-ts-{Guid.NewGuid():N}");
		Directory.CreateDirectory(_dir);
		DatabaseUtils.CustomDatabaseFolder = _dir;
		DatabaseUtils.InvalidateDatabaseFolder();
		DatabaseUtils.Database.Clear();
	}

	public void Dispose() {
		DatabaseUtils.Database.Clear();
		DatabaseUtils.CustomDatabaseFolder = null;
		DatabaseUtils.InvalidateDatabaseFolder();
		try { Directory.Delete(_dir, recursive: true); } catch { }
	}

	[Fact]
	public void OnlyConfirmedDeletionGetsRedBadge() {
		var deleted = new FileEntry { Path = Path.Combine(_dir, "deleted.mp4") };
		var missing = new FileEntry { Path = Path.Combine(_dir, "missing.mp4") };
		DatabaseUtils.Database.Add(deleted);
		DatabaseUtils.Database.Add(missing);
		ScanEngine.RecordDeletion(deleted, keepForMatching: true);
		Assert.True(ScanEngine.PathIsTombstone(deleted.Path));
		Assert.False(ScanEngine.PathIsOffline(deleted.Path));
		Assert.False(ScanEngine.PathIsTombstone(missing.Path));
		Assert.True(ScanEngine.PathIsOffline(missing.Path));
	}

	[Fact]
	public void SameFolderRename_IsRelinked_NotTombstoned() {
		// The "old" location: analyzed entry whose file has since been moved away.
		string oldPath = Path.Combine(_dir, "old-location.mp4");
		string newPath = Path.Combine(_dir, "new-location.mp4");
		var content = new byte[200_000];
		for (int i = 0; i < content.Length; i++)
			content[i] = (byte)(i * 17 & 0xFF);
		File.WriteAllBytes(newPath, content); // file exists only at the NEW path

		var dbEntry = new FileEntry {
			_Path = oldPath,
			Folder = _dir,
			FileSize = new FileInfo(newPath).Length,
			OsHash = OsHashUtils.TryCompute(newPath), // same content -> same hash
		};
		dbEntry.grayBytes[0] = new byte[] { 1, 2, 3 };
		DatabaseUtils.Database.Add(dbEntry);

		// A move is not a software deletion, even before relinking.
		Assert.True(ScanEngine.PathIsOffline(oldPath));
		Assert.False(ScanEngine.PathIsTombstone(oldPath));

		// BuildFileList encounters the file at its new path and relinks.
		var engine = new ScanEngine();
		var relinkBySize = new Dictionary<long, List<FileEntry>> {
			[dbEntry.FileSize] = new List<FileEntry> { dbEntry }
		};
		Assert.True(engine.TryRelinkMovedFile(new FileEntry(newPath), relinkBySize));

		// The entry now lives at the new path with its analysis intact — and is no tombstone.
		Assert.Equal(newPath, dbEntry.Path);
		Assert.NotEmpty(dbEntry.grayBytes);
		Assert.False(ScanEngine.PathIsTombstone(dbEntry.Path));
		Assert.False(ScanEngine.PathIsOffline(dbEntry.Path));
		// And no stale entry remains at the old path that could grow a badge.
		Assert.DoesNotContain(DatabaseUtils.Database, e => e.Path == oldPath);
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public void CrossFolderHashMatch_KeepsBothPathsThroughEditorRoundTrip(bool originalExists) {
		string folder = Directory.CreateDirectory(Path.Combine(_dir, "other")).FullName;
		string original = Path.Combine(_dir, "video.mp4");
		string copy = Path.Combine(folder, "video.mp4");
		File.WriteAllBytes(original, new byte[200_000]);
		File.Copy(original, copy);
		var old = new FileEntry(original) { OsHash = OsHashUtils.TryCompute(original) };
		var current = new FileEntry(copy) { OsHash = OsHashUtils.TryCompute(copy) };
		Assert.NotNull(old.OsHash);
		Assert.Equal(old.OsHash, current.OsHash);
		if (!originalExists) File.Delete(original);
		DatabaseUtils.Database.Add(old);
		var engine = new ScanEngine();
		engine.Settings.IncludeList.Add(_dir);
		engine.Settings.IncludeList.Add(folder);
		Assert.False(engine.TryRelinkMovedFile(current, new() { [old.FileSize] = new() { old } }));
		Assert.True(DatabaseUtils.Database.Add(current));
		Assert.Equal(original, old.Path);

		// The editor exports/imports JSON and rebuilds the path-keyed set on save.
		string json = Path.Combine(_dir, "editor.json");
		Assert.True(ScanEngine.ExportDataBaseToJson(json, new()));
		Assert.True(ScanEngine.ImportDataBaseFromJson(json, new()));
		Assert.Equal(2, DatabaseUtils.Database.Count);
		Assert.Contains(old, DatabaseUtils.Database);
		Assert.Contains(current, DatabaseUtils.Database);

		// Neither entry has frame data, so only OsHash can produce this group.
		engine.ElapsedTimer.Start();
		engine.ScanForDuplicates();
		Assert.Equal(2, engine.Duplicates.Count);
		Assert.Single(engine.Duplicates.Select(d => d.GroupId).Distinct());
		Assert.Contains(engine.Duplicates, d => d.Path == original);
		Assert.Contains(engine.Duplicates, d => d.Path == copy);
		Assert.All(engine.Duplicates, d => Assert.True(d.IsOsHashCandidate));
	}

	[Fact]
	public void CrossFolderHashMatch_GroupsTwoOfflineEntries() {
		string firstFolder = Path.Combine(_dir, "archive-a");
		string secondFolder = Path.Combine(_dir, "archive-b");
		Directory.CreateDirectory(firstFolder);
		Directory.CreateDirectory(secondFolder);
		const string osHash = "0000000000000042";
		var first = new FileEntry {
			_Path = Path.Combine(firstFolder, "video.mp4"),
			Folder = firstFolder,
			FileSize = 200_000,
			OsHash = osHash,
		};
		var second = new FileEntry {
			_Path = Path.Combine(secondFolder, "video.mp4"),
			Folder = secondFolder,
			FileSize = 200_000,
			OsHash = osHash,
		};
		DatabaseUtils.Database.Add(first);
		DatabaseUtils.Database.Add(second);

		var engine = new ScanEngine();
		engine.Settings.ScanAgainstEntireDatabase = true;
		engine.ElapsedTimer.Start();
		engine.ScanForDuplicates();

		Assert.Equal(2, engine.Duplicates.Count);
		Assert.Single(engine.Duplicates.Select(d => d.GroupId).Distinct());
		Assert.Contains(engine.Duplicates, d => d.Path == first.Path);
		Assert.Contains(engine.Duplicates, d => d.Path == second.Path);
		Assert.All(engine.Duplicates, d => Assert.True(d.IsOsHashCandidate));
		Assert.All(engine.Duplicates, d => Assert.True(d.HasInsufficientAnalysisData));
	}

	[Fact]
	public async Task DatabaseOnlyCompare_LoadsAndMatchesOfflineRecords() {
		string firstFolder = Path.Combine(_dir, "offline-a");
		string secondFolder = Path.Combine(_dir, "offline-b");
		Directory.CreateDirectory(firstFolder);
		Directory.CreateDirectory(secondFolder);
		const string osHash = "0000000000000042";
		DatabaseUtils.Database.Add(new FileEntry {
			_Path = Path.Combine(firstFolder, "video.mp4"),
			Folder = firstFolder,
			FileSize = 200_000,
			OsHash = osHash,
		});
		DatabaseUtils.Database.Add(new FileEntry {
			_Path = Path.Combine(secondFolder, "video.mp4"),
			Folder = secondFolder,
			FileSize = 200_000,
			OsHash = osHash,
		});
		for (int i = 0; i < 2; i++) {
			string folder = Path.Combine(_dir, $"ai-cache-{i}");
			Directory.CreateDirectory(folder);
			DatabaseUtils.Database.Add(new FileEntry {
				_Path = Path.Combine(folder, $"partial-{i}.mp4"),
				Folder = folder,
				FileSize = 300_000,
				mediaInfo = new MediaInfo {
					Duration = TimeSpan.FromSeconds(10),
					Streams = Array.Empty<MediaInfo.StreamInfo>(),
				},
			});
		}
		DatabaseUtils.SaveDatabase();
		DatabaseUtils.Database.Clear();

		var engine = new ScanEngine();
		engine.Settings.CustomDatabaseFolder = _dir;
		engine.Settings.EnablePartialClipDetection = false;
		engine.Settings.EnableAiPartialDetection = true;
		var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var aborted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		engine.ScanDone += (_, _) => completed.TrySetResult();
		engine.ScanAborted += (_, _) => aborted.TrySetResult();

		engine.StartCompare();
		Task finished = await Task.WhenAny(completed.Task, aborted.Task, Task.Delay(TimeSpan.FromSeconds(30)));

		Assert.Same(completed.Task, finished);
		Assert.Equal(4, DatabaseUtils.Database.Count);
		Assert.Equal(2, engine.Duplicates.Count);
		Assert.Single(engine.Duplicates.Select(d => d.GroupId).Distinct());
		Assert.All(engine.Duplicates, d => Assert.True(d.IsOsHashCandidate));
		Assert.All(engine.Duplicates, d => Assert.True(d.HasInsufficientAnalysisData));
	}

	[Fact]
	public void CrossFolderHashMatch_DoesNotGroupDifferentFileSizes() {
		string firstFolder = Path.Combine(_dir, "size-a");
		string secondFolder = Path.Combine(_dir, "size-b");
		Directory.CreateDirectory(firstFolder);
		Directory.CreateDirectory(secondFolder);
		const string osHash = "0000000000000042";
		DatabaseUtils.Database.Add(new FileEntry {
			_Path = Path.Combine(firstFolder, "video.mp4"),
			Folder = firstFolder,
			FileSize = 200_000,
			OsHash = osHash,
		});
		DatabaseUtils.Database.Add(new FileEntry {
			_Path = Path.Combine(secondFolder, "video.mp4"),
			Folder = secondFolder,
			FileSize = 200_001,
			OsHash = osHash,
		});

		var engine = new ScanEngine();
		engine.Settings.ScanAgainstEntireDatabase = true;
		engine.ElapsedTimer.Start();
		engine.ScanForDuplicates();

		Assert.Empty(engine.Duplicates);
	}
}
