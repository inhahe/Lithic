// The prompt a restore asks for a disc with (DiscInsertPrompt, InsertDiscDialog).
//
// Run against the app's own dialog, on a dispatcher, with the simulated burner's
// shelf standing for the drives (this machine's drives hold none of these
// discs): a disc there already is answered with unasked; one put in while the
// dialog is up is found and answered with; Skip, Stop, the restore's cancel and
// a folder given each end it as they should.

using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Threading;
using LithicBackup;
using LithicBackup.Core.Interfaces;
using LithicBackup.Harness;
using LithicBackup.Infrastructure.Burning;
using LithicBackup.Services;
using LithicBackup.Views;

namespace DiscPromptTest;

internal static class Program
{
    static int _failures, _checks;

    static void Check(bool cond, string msg)
    {
        _checks++;
        Console.WriteLine((cond ? "  ✓ " : "  ✗ FAIL: ") + msg);
        if (!cond) _failures++;
    }

    [STAThread]
    static int Main()
    {
        string root = ScratchFolder.Create("lithic_discprompt_");
        try
        {
            // The app's resources (the dialog's styles) without running the app:
            // see editor_save_test for why each line is needed.
            typeof(Application).GetField("_resourceAssembly", BindingFlags.NonPublic | BindingFlags.Static)!
                .SetValue(null, typeof(App).Assembly);
            App.SkipStartupForTests = true;
            var app = new App();
            app.InitializeComponent();

            var dispatcher = Dispatcher.CurrentDispatcher;
            dispatcher.UnhandledException += (_, e) =>
            {
                Console.WriteLine("  ✗ FAIL: unhandled in the app: " + e.Exception);
                _failures++;
                e.Handled = true;
            };
            dispatcher.InvokeAsync(async () =>
            {
                try { await RunAsync(root); }
                catch (Exception ex) { Console.WriteLine("  ✗ FAIL: unhandled " + ex); _failures++; }
                finally
                {
                    foreach (Window w in Application.Current.Windows.OfType<Window>().ToList())
                    {
                        try { w.Close(); } catch { }
                    }
                    dispatcher.InvokeShutdown();
                }
            });
            Dispatcher.Run();
        }
        finally
        {
            Check(ScratchFolder.Delete(root), $"the harness leaves no scratch folder behind ({root})");
        }
        Console.WriteLine();
        Console.WriteLine(_failures == 0 ? $"ALL {_checks} CHECKS PASSED" : $"{_failures} OF {_checks} CHECK(S) FAILED");
        return _failures == 0 ? 0 : 1;
    }

    const string File1 = @"C\docs\f.txt";
    const string File2 = @"C\docs\g.txt";
    const string File3 = @"C\docs\h.txt";
    const string File4 = @"C\docs\i.txt";

    /// <summary>A simulated burner whose shelf is its own folder under <paramref name="root"/>.</summary>
    static SimulatedDiscBurner Burner(string root, string name) =>
        new() { ShelfDirectory = Path.Combine(root, "shelf-" + name) };

    /// <summary>
    /// A disc on <paramref name="burner"/>'s shelf (or, with no burner, a folder at
    /// <paramref name="at"/>), named <paramref name="id"/> by an identity file
    /// (none for null), holding <paramref name="files"/>.
    /// </summary>
    static string Disc(SimulatedDiscBurner? burner, int n, string? id, string? at = null, params string[] files)
    {
        string dir = at ?? burner!.GetDiscPath("SIM_RECORDER_0", n);
        Directory.CreateDirectory(dir);
        if (id is not null)
            File.WriteAllText(Path.Combine(dir, "LithicBackup-Disc.id"), $"LithicBackup disc\nset s1\ndisc {id}\n");
        foreach (string file in files)
        {
            string path = Path.Combine(dir, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, file);
        }
        return dir;
    }

    static InsertDiscDialog[] Dialogs() => Application.Current.Windows.OfType<InsertDiscDialog>().ToArray();

    static async Task<bool> WaitFor(Func<bool> condition, int ms)
    {
        for (int waited = 0; waited < ms; waited += 50)
        {
            if (condition())
                return true;
            await Task.Delay(50);
        }
        return condition();
    }

    /// <summary>The prompt's answer, or what it threw, within <paramref name="ms"/>; null both when it has not ended.</summary>
    static async Task<(bool Ended, string? Root, Exception? Thrown)> Outcome(Task<string?> asked, int ms)
    {
        if (await Task.WhenAny(asked, Task.Delay(ms)) != asked)
            return (false, null, null);
        try { return (true, await asked, null); }
        catch (Exception ex) { return (true, null, ex); }
    }

    static async Task RunAsync(string root)
    {
        var needed = new DiscNeeded("Disc-002", "aaaa", 3, [File1, File2], null);

        Console.WriteLine("=== 1. which drive or folder holds the disc asked for ===");
        {
            string right = Disc(null, 0, "aaaa", Path.Combine(root, "right"), File1);
            string other = Disc(null, 0, "bbbb", Path.Combine(root, "other"), File1);
            string copied = Disc(null, 0, null, Path.Combine(root, "copied"), File1);
            string empty = Disc(null, 0, null, Path.Combine(root, "empty"));
            Check(DiscPrompting.Holds(needed, right, volumeLabel: null) is null, "a disc whose identity names it holds it");
            Check(DiscPrompting.Holds(needed, other, volumeLabel: null)?.Contains("another disc") == true,
                "one whose identity names another does not, and says so");
            Check(DiscPrompting.Holds(needed, copied, volumeLabel: null) is null,
                "a folder without an identity that holds the file the restore reads does");
            Check(DiscPrompting.Holds(needed, empty, volumeLabel: null)?.Contains(File1) == true,
                "one that does not hold it does not, and says which file it lacks");
            string partial = Disc(null, 0, "aaaa", Path.Combine(root, "partial"));
            Check(DiscPrompting.Holds(needed, partial, volumeLabel: null)?.Contains(File1) == true,
                "one whose identity names it, with none of the files the restore reads, does not, and says so");
            string oneGone = Disc(null, 0, "aaaa", Path.Combine(root, "one gone"), File2);
            Check(DiscPrompting.Holds(needed, oneGone, volumeLabel: "DISC_002") is null,
                "the disc, a file the restore reads gone from it, still holds it (that file fails alone)");
            Check(DiscPrompting.Holds(needed, copied, volumeLabel: "DISC_002")?.Contains("identity") == true,
                "a drive whose disc carries no identity is not a disc that carries one, whatever files it holds");
            string unreadable = Disc(null, 0, "aaaa", Path.Combine(root, "unreadable"), File1);
            using (new FileStream(Path.Combine(unreadable, "LithicBackup-Disc.id"), FileMode.Open, FileAccess.Read, FileShare.None))
                Check(DiscIdentity.RefusedByIdentity("aaaa", "Disc-002", unreadable, isDrive: true) is null
                      && DiscIdentity.RefusedByIdentity("aaaa", "Disc-002", copied, isDrive: true) is not null
                      && DiscIdentity.RefusedByIdentity("aaaa", "Disc-002", copied, isDrive: false) is null,
                    "an identity file that cannot be read refuses no disc (one going bad is still the disc); none on a drive does");
            Check(DiscIdentity.RefusedByIdentity("aaaa", "Disc-002", Path.Combine(root, "a|name"), isDrive: true) is null,
                "a drive whose root cannot be looked in is not taken to have no identity file");
            var four = needed with { PhysicalDiscId = null, Samples = [File1, File2, File3, File4] };
            string oneOfFour = Disc(null, 0, null, Path.Combine(root, "one of four"), File1);
            string twoOfFour = Disc(null, 0, null, Path.Combine(root, "two of four"), File1, File3);
            Check(DiscPrompting.Holds(four, oneOfFour, volumeLabel: null)?.Contains("only 1 of the 4") == true
                  && DiscPrompting.Holds(four, twoOfFour, volumeLabel: null) is null,
                "with no identity to say, it holds it with half its files looked for there, not with one");
            var unnamed = needed with { PhysicalDiscId = null, Samples = [] };
            Check(DiscPrompting.Holds(unnamed, empty, volumeLabel: "DISC_002") is null
                  && DiscPrompting.Holds(unnamed, empty, volumeLabel: "DISC_003") is not null
                  && DiscPrompting.Holds(unnamed, empty, volumeLabel: "DISCBURN") is not null,
                "a disc from before discs carried an identity, with no file to name, by its volume name");
        }

        Console.WriteLine();
        Console.WriteLine("=== 2. a disc there already is answered with, unasked ===");
        {
            // The simulated shelf keeps each session a folder of its own, the
            // identity in the first: the session asked for is the one holding
            // the file the restore reads.
            var burner = Burner(root, "there");
            Disc(burner, 1, "aaaa", files: @"C\docs\earlier.txt");
            string session = Disc(burner, 2, null, files: File1);
            var (ended, got, thrown) = await Outcome(DiscInsertPrompt.Create(burner)(needed, default), 5000);
            Check(ended && thrown is null && got == session && Dialogs().Length == 0,
                $"answered with the shelf's session holding its file, no dialog shown (got {got ?? thrown?.Message})");
        }

        Console.WriteLine();
        Console.WriteLine("=== 3. asked for, a disc put in is found and answered with ===");
        {
            var burner = Burner(root, "later");
            var asked = DiscInsertPrompt.Create(burner)(needed, default);
            Check(await WaitFor(() => Dialogs().Length == 1, 5000), "not there, it is asked for");
            var dialog = Dialogs().FirstOrDefault();
            string text = dialog is null ? "" : string.Join(" ", LogicalChildren(dialog).OfType<System.Windows.Controls.TextBlock>().Select(t => t.Text));
            Check(text.Contains("Disc-002", StringComparison.Ordinal) && text.Contains("3 of this restore's files", StringComparison.Ordinal),
                $"by its label, with how many files are on it (\"{text}\")");
            string disc = Disc(burner, 1, "aaaa", files: File1);
            var (ended, got, thrown) = await Outcome(asked, 10000);
            Check(ended && got == disc && thrown is null, $"put in, it is found and answered with (got {got ?? thrown?.Message})");
            Check(await WaitFor(() => Dialogs().Length == 0, 2000), "and the dialog closes");
        }

        Console.WriteLine();
        Console.WriteLine("=== 4. Skip, Stop, and the restore's cancel ===");
        {
            var burner = Burner(root, "none");
            var asked = DiscInsertPrompt.Create(burner)(needed, default);
            await WaitFor(() => Dialogs().Length == 1, 5000);
            Dialogs().Single().OnSkip(null!, null!);
            var (ended, got, thrown) = await Outcome(asked, 2000);
            Check(ended && got is null && thrown is null, "Skip answers no disc: the restore goes on without it");

            asked = DiscInsertPrompt.Create(burner)(needed, default);
            await WaitFor(() => Dialogs().Length == 1, 5000);
            Dialogs().Single().OnStop(null!, null!);
            (ended, _, thrown) = await Outcome(asked, 2000);
            Check(ended && thrown is OperationCanceledException, $"Stop stops the restore ({thrown?.GetType().Name})");

            using var cts = new CancellationTokenSource();
            asked = DiscInsertPrompt.Create(burner)(needed, cts.Token);
            await WaitFor(() => Dialogs().Length == 1, 5000);
            cts.Cancel();
            (ended, _, thrown) = await Outcome(asked, 2000);
            Check(ended && thrown is OperationCanceledException && await WaitFor(() => Dialogs().Length == 0, 2000),
                $"the restore's cancel closes the dialog and stops it ({thrown?.GetType().Name})");

            asked = DiscInsertPrompt.Create(burner)(needed, default);
            await WaitFor(() => Dialogs().Length == 1, 5000);
            Dialogs().Single().Close();
            (ended, got, thrown) = await Outcome(asked, 2000);
            Check(ended && got is null && thrown is null, "the window closed skips the disc, as Skip does");
        }

        Console.WriteLine();
        Console.WriteLine("=== 5. a folder given ===");
        {
            var burner = Burner(root, "folders");
            string other = Disc(null, 0, "bbbb", Path.Combine(root, "another disc"), File1);
            string right = Disc(null, 0, null, Path.Combine(root, "its files"), File1);
            var asked = DiscInsertPrompt.Create(burner)(needed with { Problem = "The disc in the drive is another disc." }, default);
            await WaitFor(() => Dialogs().Length == 1, 5000);
            var dialog = Dialogs().Single();
            string Problem() => string.Join(" ", LogicalChildren(dialog).OfType<System.Windows.Controls.TextBlock>()
                .Where(t => t.Name == "ProblemText" && t.Visibility == Visibility.Visible).Select(t => t.Text));
            Check(Problem().Contains("another disc", StringComparison.Ordinal), $"asked again, it says what was wrong (\"{Problem()}\")");
            await Task.Delay(3500);
            Check(Problem().Contains("another disc", StringComparison.Ordinal),
                $"and goes on saying so, its looks in the drives finding nothing to say (\"{Problem()}\")");
            dialog.UseFolder(other);
            Check(!asked.IsCompleted && Problem().Contains("holds another disc", StringComparison.Ordinal),
                $"another disc's folder is refused, saying so (\"{Problem()}\")");
            dialog.UseFolder(right);
            var (ended, got, thrown) = await Outcome(asked, 2000);
            Check(ended && got == right && thrown is null, $"a folder of its files is answered with (got {got ?? thrown?.Message})");
        }

        Console.WriteLine();
        Console.WriteLine("=== 6. an answer is not held up by a look still going ===");
        {
            // A look in a drive spinning up can take seconds.
            var look = new TaskCompletionSource();
            var asked = ModelessPrompt.AskAsync<InsertDiscDialog, (string? Root, bool Stop)>(answer =>
            {
                var dialog = new InsertDiscDialog(needed, "Looking for it in the drives…");
                dialog.Answered += (given, stopped) => answer((given, stopped));
                return dialog;
            }, (_, _) => look.Task, default);
            await WaitFor(() => Dialogs().Length == 1, 5000);
            Dialogs().Single().OnSkip(null!, null!);
            bool ended = await Task.WhenAny(asked, Task.Delay(2000)) == asked;
            look.SetResult();
            Check(ended, "Skip answers at once, the look still going");
        }

        Console.WriteLine();
        Console.WriteLine("=== 7. while it looks, it says why a disc in a drive is not the one ===");
        {
            // The drives stood for by folders: a film in one; another set's
            // Disc-002 put in another; the drives failing to be looked in; the
            // disc taken out; then the disc asked for.
            var burner = Burner(root, "drives");
            string film = Disc(null, 0, null, Path.Combine(root, "drive with a film"));
            string wrong = Disc(null, 0, "bbbb", Path.Combine(root, "drive with another"), File1);
            string right = Disc(null, 0, "aaaa", Path.Combine(root, "drive with it"), File1);
            var drives = new System.Runtime.CompilerServices.StrongBox<(string Root, string Label)[]?>([]);
            var asked = DiscInsertPrompt.Create(burner, () => drives.Value ?? throw new IOException("the drive faulted"))(needed, default);
            Check(await WaitFor(() => Dialogs().Length == 1, 5000), "in no drive, it is asked for");
            var dialog = Dialogs().FirstOrDefault();
            string Problem() => dialog is null ? "" : string.Join(" ", LogicalChildren(dialog).OfType<System.Windows.Controls.TextBlock>()
                .Where(t => t.Name == "ProblemText" && t.Visibility == Visibility.Visible).Select(t => t.Text));
            drives.Value = [(film, "FILM"), (wrong, "DISC_002")];
            Check(await WaitFor(() => Problem().Contains("holds another disc", StringComparison.Ordinal), 5000),
                $"another disc of its label put in, it says so, a film in another drive no news (\"{Problem()}\")");
            drives.Value = null;
            await Task.Delay(3500);
            Check(Problem().Contains("holds another disc", StringComparison.Ordinal),
                $"the drives failing to be looked in, what it said stands (\"{Problem()}\")");
            drives.Value = [];
            Check(await WaitFor(() => Problem().Length == 0, 5000), $"taken out, it says no more of it (\"{Problem()}\")");
            drives.Value = [(right, "DISC_002")];
            var (ended, got, thrown) = await Outcome(asked, 5000);
            Check(ended && got == right && thrown is null, $"the disc put in, it is answered with (got {got ?? thrown?.Message})");
        }
    }

    static IEnumerable<DependencyObject> LogicalChildren(DependencyObject parent)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>())
        {
            yield return child;
            foreach (var below in LogicalChildren(child))
                yield return below;
        }
    }
}
