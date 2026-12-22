using System.Diagnostics;
using Y51_SE2Online.Sync;

// Last-seen write checks: noting players as online must not wait for the disk. The note is made once a minute on the
// server's network thread, under the list's lock; a slow disk held up that thread, and the game thread with it, for up to
// 1.1 s (19 Dec 2026).
// Usage: dotnet run --project Tests/LastSeenWriteChecks -c Release

int failures = 0;
void Check(string name, bool ok, string detail)
{
	Console.WriteLine($"[{(ok ? "PASS" : "FAIL")}] {name}: {detail}");
	if (!ok) failures++;
}

string folder = Path.Combine(Path.GetTempPath(), "lastseen-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(folder);
string path = Path.Combine(folder, "access.json");
bool Until(Func<bool> done) => SpinWait.SpinUntil(done, 5000);
AccessList Saved() => AccessList.Load(path);
// Windows cannot replace a file somebody has open, so the checks watch its size and read it only once it has changed.
long Size() => new FileInfo(path) is { Exists: true } file ? file.Length : 0;

try
{
	// 1. The note reaches the file.
	var list = AccessList.Load(path);
	list.MarkSeen([(1UL, "Ann", 11L)], 100_000);
	Check("written", Until(() => Size() > 0) && Saved().SeenCopy() is [{ Name: "Ann", LastSeenUnixMs: 100_000 }], "Ann, at 100000");

	// 2. The disk is stuck: the file cannot be written for a while. Noting the players goes on, and so does asking the list.
	Exception? thrown = null;
	var watch = Stopwatch.StartNew();
	using (new FileStream(path + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None))
	{
		try { list.MarkSeen([(1UL, "Ann", 11L), (2UL, "Bob", 22L)], 200_000); }
		catch (Exception e) { thrown = e; }
		Check("stuck disk does not reach the caller", thrown == null && watch.ElapsedMilliseconds < 500, thrown == null ? $"back after {watch.ElapsedMilliseconds} ms" : thrown.GetType().Name);
		Check("the list still answers", list.SeenCopy().Length == 2 && !list.IsAdmin(1), "two players known");
		Thread.Sleep(200);
	}

	// 3. Later notes write what the failed one could not.
	long minute = 200_000;
	Check("made good by a later note", Until(() =>
	{
		list.MarkSeen([(2UL, "Bob", 22L)], minute += 60_000);
		Thread.Sleep(50);
		return Saved().SeenCopy().Length == 2;
	}), $"Ann and Bob in the file after {(minute - 200_000) / 60_000} more");

	// 4. A ban right after a note: whichever write comes last, the file must hold the ban.
	for (int i = 0; i < 200; i++)
	{
		list.MarkSeen([(3UL, "Cid", 33L)], 100_000_000 + i * 60_000L, force: true);
		list.SetHome(100UL + (ulong)i, new HomeEntry { World = "w", Name = "h" + i, Grid = "g", X = i });
	}
	Thread.Sleep(500);
	Check("a later change is never overwritten by an older note", Saved().Homes.Count == 200, $"{Saved().Homes.Count} of 200 homes in the file");
}
finally { Directory.Delete(folder, true); }

Console.WriteLine(failures == 0 ? "all passed" : $"{failures} failed");
return failures == 0 ? 0 : 1;
