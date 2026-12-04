using System.Globalization;
using Termyn.Core.Sync;
using Termyn.Perf.Tests;
using Termyn.Platform.Windows;

// Seeds a profile folder for Termyn to run over with TERMYN_PROFILE set: the reference account in
// its cache, a token, and settings that let a copy close when it's told to rather than going to the
// tray. A folder this seeded before is cleared first; any other folder has to be empty or new, so a
// slip of the path can't take something else with it.
//
//   dotnet run --project tools/perf -- <folder> [tasks] [--no-token]
//
// The token is forty zeros. It's only ever sent through HTTPS_PROXY to a closed port on this
// machine, which the scripts beside this set, so the first sync takes the path a real one does and
// fails there, offline. Without a token the window opens waiting for one, which skips that path.
if (args.Length == 0)
{
    Console.Error.WriteLine("Usage: Termyn.PerfProfile <folder> [tasks] [--no-token]");
    return 1;
}

var folder = Path.GetFullPath(args[0]);
var tasks = args.Length > 1 && int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out var asked) ? asked : ReferenceAccount.Tasks;

const string Marker = ".termyn-perf-profile";

// The lock a copy running over this profile holds, taken and kept until the seeding's done, so a
// running copy doesn't have its cache cleared out from under it, and one can't start halfway through.
using var instance = new WindowsSingleInstance(WindowsSingleInstance.ProfileScope(folder));
if (!instance.TryAcquire())
{
    Console.Error.WriteLine($"Termyn is running over {folder}, so it's been left alone. Close that copy first.");
    return 1;
}

if (Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any())
{
    if (!File.Exists(Path.Combine(folder, Marker)))
    {
        Console.Error.WriteLine($"{folder} has things in it and wasn't seeded by this, so it's been left alone. Give it an empty or new folder.");
        return 1;
    }

    Directory.Delete(folder, recursive: true);
}

Directory.CreateDirectory(folder);
File.WriteAllText(Path.Combine(folder, Marker), string.Empty);

using (var store = new SqliteSnapshotStore(Path.Combine(folder, "cache.db")))
{
    ReferenceAccount.Seed(store, tasks);
}

File.WriteAllText(Path.Combine(folder, "config.json"), """{"schemaVersion":1,"closeToTray":false,"launchAtLogin":false}""");

if (!args.Contains("--no-token")) new DpapiSecretStore(new WindowsAppPaths(folder)).SetToken(new string('0', 40));

Console.WriteLine($"Seeded {tasks:N0} tasks into {folder}");
return 0;
