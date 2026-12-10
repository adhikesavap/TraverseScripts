using Microsoft.Data.SqlClient;

namespace TraverseScripts;

/// <summary>
/// How the deploy and verify modes reach a server. Windows authentication by default - what
/// RunUpdates.bat uses ("sqlcmd -E"), so no secret is involved at all. A SQL login is
/// supported for servers that do not accept Windows authentication.
///
/// The password is NEVER a command-line argument (it would show in the process list and in shell
/// history) and is never printed or logged. It comes from SQLCMDPASSWORD - the variable sqlcmd
/// itself reads - or from a hidden prompt, and reaches sqlcmd through the child process's
/// environment. Same arrangement as Run-SweepTest.ps1.
/// </summary>
internal sealed class SqlLogin
{
    public const string PasswordVariable = "SQLCMDPASSWORD";

    private SqlLogin(string server, string? user, string? password)
    {
        Server = server;
        User = user;
        Password = password;
    }

    public string Server { get; }

    /// <summary>SQL login name, or null for Windows authentication.</summary>
    public string? User { get; }

    private string? Password { get; }

    public bool Integrated => User is null;

    public string Describe() => Integrated
        ? $"Windows authentication ({Environment.UserDomainName}\\{Environment.UserName})"
        : $"SQL login '{User}' (password from {PasswordVariable} or prompt - never logged)";

    public static SqlLogin Windows(string server) => new(server, null, null);

    /// <summary>
    /// A SQL login. Reads SQLCMDPASSWORD, else prompts with the input hidden. Refuses when neither
    /// is possible (input redirected and no variable) rather than hanging or proceeding blind.
    /// </summary>
    public static SqlLogin Sql(string server, string user, Func<string?> environment, Func<string?> prompt)
    {
        string? password = environment();

        if (string.IsNullOrEmpty(password))
            password = prompt();

        if (string.IsNullOrEmpty(password))
            throw new InvalidOperationException(
                $"No password for SQL login '{user}'. Set {PasswordVariable} or run interactively.");

        return new SqlLogin(server, user, password);
    }

    /// <summary>
    /// Connection string for the tool's own catalog queries. <paramref name="readOnly"/> sets
    /// ApplicationIntent=ReadOnly so the intent is visible server-side, as BaselineReader does.
    /// </summary>
    public string ConnectionString(string database, bool readOnly)
    {
        var builder = new SqlConnectionStringBuilder
        {
            DataSource = Server,
            InitialCatalog = database,
            TrustServerCertificate = true,
            ApplicationName = readOnly ? "TraverseScripts-Deploy (read-only probe)" : "TraverseScripts-Deploy",
            ApplicationIntent = readOnly ? ApplicationIntent.ReadOnly : ApplicationIntent.ReadWrite,
            ConnectTimeout = 30,
            CommandTimeout = 600,
        };

        if (Integrated)
        {
            builder.IntegratedSecurity = true;
        }
        else
        {
            builder.UserID = User;
            builder.Password = Password;
        }

        return builder.ConnectionString;
    }

    /// <summary>sqlcmd's authentication switches: -E, or -U with the password in the environment.</summary>
    public IEnumerable<string> SqlcmdArguments() => Integrated ? ["-E"] : ["-U", User!];

    /// <summary>Environment for the sqlcmd child process. Empty for Windows authentication.</summary>
    public IReadOnlyDictionary<string, string> SqlcmdEnvironment() =>
        Integrated
            ? new Dictionary<string, string>()
            : new Dictionary<string, string> { [PasswordVariable] = Password! };

    /// <summary>Reads a line without echoing it. Null when input is redirected.</summary>
    public static string? PromptHidden(string label)
    {
        if (Console.IsInputRedirected)
            return null;

        Console.Write(label);
        var chars = new List<char>();

        while (true)
        {
            var key = Console.ReadKey(intercept: true);

            if (key.Key == ConsoleKey.Enter)
                break;

            if (key.Key == ConsoleKey.Backspace)
            {
                if (chars.Count > 0)
                    chars.RemoveAt(chars.Count - 1);

                continue;
            }

            if (!char.IsControl(key.KeyChar))
                chars.Add(key.KeyChar);
        }

        Console.WriteLine();
        return new string([.. chars]);
    }
}
