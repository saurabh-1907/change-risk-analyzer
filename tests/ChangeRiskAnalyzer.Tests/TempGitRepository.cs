using LibGit2Sharp;

namespace ChangeRiskAnalyzer.Tests;

/// <summary>
/// Builds a throwaway Git repository on disk so scoring is tested against real commit history.
/// </summary>
/// <remarks>
/// <para>
/// Mocking Git here would have tested nothing worth testing. The interesting behaviour of this
/// tool <i>is</i> its reading of history: how rename detection interacts with churn, how author
/// identity is deduplicated by email, what a hunk header parses to, what happens at the root
/// commit with no parent. A mock would encode my assumptions about libgit2 and then confirm them,
/// which is the failure mode where a test suite is green and the tool is wrong.
/// </para>
/// <para>
/// A real repository costs roughly a hundred milliseconds to build and removes that whole class
/// of false confidence.
/// </para>
/// </remarks>
public sealed class TempGitRepository : IDisposable
{
    private static readonly Identity DefaultIdentity = new("Test Author", "test@example.com");

    /// <summary>Creates an initialised repository in a unique temporary directory.</summary>
    public TempGitRepository()
    {
        Path = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "cra-test-" + Guid.NewGuid().ToString("n")[..12]);

        Directory.CreateDirectory(Path);
        Repository.Init(Path);

        Repo = new Repository(Path);

        // Committer identity is supplied per commit, so the test does not depend on whatever
        // global git config happens to exist on the machine running it.
        Repo.Config.Set("user.name", DefaultIdentity.Name);
        Repo.Config.Set("user.email", DefaultIdentity.Email);
    }

    /// <summary>The repository's working directory.</summary>
    public string Path { get; }

    /// <summary>The open repository handle.</summary>
    public Repository Repo { get; }

    /// <summary>Writes a file, stages it and commits.</summary>
    /// <param name="relativePath">Path relative to the working directory.</param>
    /// <param name="content">The file's new content.</param>
    /// <param name="message">The commit message.</param>
    /// <param name="authorEmail">The author's email, which is how identity is deduplicated.</param>
    /// <returns>The new commit.</returns>
    public Commit Commit(
        string relativePath,
        string content,
        string message,
        string authorEmail = "test@example.com")
    {
        string full = System.IO.Path.Combine(Path, relativePath);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);

        Commands.Stage(Repo, relativePath);

        var signature = new Signature(new Identity("Test Author", authorEmail), DateTimeOffset.Now);
        return Repo.Commit(message, signature, signature);
    }

    /// <summary>Deletes a file and commits the deletion.</summary>
    /// <param name="relativePath">Path relative to the working directory.</param>
    /// <param name="message">The commit message.</param>
    /// <returns>The new commit.</returns>
    public Commit Delete(string relativePath, string message)
    {
        File.Delete(System.IO.Path.Combine(Path, relativePath));
        Commands.Stage(Repo, relativePath);

        var signature = new Signature(DefaultIdentity, DateTimeOffset.Now);
        return Repo.Commit(message, signature, signature);
    }

    /// <summary>Writes a file without committing it.</summary>
    /// <param name="relativePath">Path relative to the working directory.</param>
    /// <param name="content">The content to write.</param>
    public void WriteFile(string relativePath, string content)
    {
        string full = System.IO.Path.Combine(Path, relativePath);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Repo.Dispose();

        try
        {
            // Git marks objects read-only, so a plain recursive delete fails on Windows.
            foreach (string file in Directory.EnumerateFiles(Path, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(Path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
            // A leaked temp directory is not worth failing a test run over.
        }
    }
}
