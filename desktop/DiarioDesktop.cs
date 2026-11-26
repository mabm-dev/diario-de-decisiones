using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows.Forms;

static class Diario
{
    const string Title = "Diario de decisiones";

    [STAThread]
    static int Main(string[] args)
    {
        bool check = false;
        string cliUrl = null;
        string cliPort = null;
        string cliDb = null;

        try
        {
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--check")
                {
                    check = true;
                }
                else if (args[i] == "--url" && i + 1 < args.Length)
                {
                    cliUrl = args[++i];
                }
                else if (args[i] == "--port" && i + 1 < args.Length)
                {
                    cliPort = args[++i];
                }
                else if (args[i] == "--db" && i + 1 < args.Length)
                {
                    cliDb = args[++i];
                }
            }

            string exeDir = AppDomain.CurrentDomain.BaseDirectory;
            Dictionary<string, string> env = LoadDotEnv(Path.Combine(exeDir, ".env"));

            string remoteUrl = FirstNonEmpty(cliUrl, GetSetting(env, "DIARIO_SERVER_URL"));
            if (!string.IsNullOrEmpty(remoteUrl))
            {
                Uri remoteUri = ParseHttpUri(remoteUrl, "La dirección DIARIO_SERVER_URL no es válida.");
                if (check)
                    return IsHealthy(remoteUri) ? 0 : 1;

                RunWindow(remoteUri, ResolveWebViewFolder(exeDir, env));
                return 0;
            }

            int port = ParsePort(FirstNonEmpty(cliPort, GetSetting(env, "DIARIO_PORT"), "8000"));
            string dbPath = FirstNonEmpty(cliDb, GetSetting(env, "DIARIO_DB"));
            Uri localUri = new Uri("http://127.0.0.1:" + port + "/");

            if (check)
                return IsHealthy(localUri) ? 0 : 1;

            Process ownedProcess = null;
            using (var mutex = new Mutex(false, @"Local\DiarioDeDecisiones_" + port))
            {
                try
                {
                    if (!mutex.WaitOne(15000))
                        throw new InvalidOperationException("El diario ya se está iniciando.");
                }
                catch (AbandonedMutexException) { }
                try
                {
                    if (!IsHealthy(localUri))
                    {
                        if (IsPortInUse(port))
                            throw new InvalidOperationException(
                                "El puerto " + port + " está ocupado o el diario está atendiendo otra solicitud.");
                        ownedProcess = StartLocalJournal(exeDir, env, port, dbPath);
                        var timer = Stopwatch.StartNew();
                        while (!IsHealthy(localUri))
                        {
                            if (timer.ElapsedMilliseconds >= 12000)
                            {
                                StopProcess(ownedProcess);
                                throw new InvalidOperationException("El diario no respondió tras iniciarlo.");
                            }
                            Thread.Sleep(300);
                        }
                    }
                }
                finally { mutex.ReleaseMutex(); }
            }

            RunWindow(localUri, ResolveWebViewFolder(exeDir, env), ownedProcess);
            return 0;
        }
        catch (Exception error)
        {
            if (!check)
                MessageBox.Show(error.Message, Title, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 2;
        }
    }

    static void RunWindow(Uri targetUri, string userDataFolder, Process ownedProcess = null)
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        try
        {
            Application.Run(new JournalWindow(targetUri, userDataFolder));
        }
        finally
        {
            StopProcess(ownedProcess);
        }
    }

    static void StopProcess(Process process)
    {
        if (process == null)
            return;
        try
        {
            if (!process.HasExited)
                process.Kill();
        }
        catch (Exception) { }
        finally
        {
            process.Dispose();
        }
    }

    static Process StartLocalJournal(string exeDir, Dictionary<string, string> env, int port, string dbPath)
    {
        string projectDir = FindProjectDirectory(exeDir, env);
        if (projectDir == null)
            throw new FileNotFoundException(
                "No se encontró app.py. Coloca el ejecutable junto al proyecto o define DIARIO_PROJECT_DIR / DIARIO_SERVER_URL.");

        string pythonExe = FindPythonExecutable(exeDir, projectDir, env);
        if (pythonExe == null)
            throw new FileNotFoundException(
                "No se encontró Python 3. Instala Python en el PATH, incluye una carpeta 'python\\python.exe' portable o define DIARIO_PYTHON.");

        string script = Path.Combine(projectDir, "app.py");
        var argBuilder = new StringBuilder();
        argBuilder.Append("\"").Append(script).Append("\" --host 127.0.0.1 --port ").Append(port);
        if (!string.IsNullOrEmpty(dbPath))
        {
            string resolvedDb = Path.IsPathRooted(dbPath) ? dbPath : Path.GetFullPath(Path.Combine(exeDir, dbPath));
            argBuilder.Append(" --db \"").Append(resolvedDb).Append("\"");
        }

        var start = new ProcessStartInfo(pythonExe, argBuilder.ToString())
        {
            WorkingDirectory = projectDir,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        foreach (KeyValuePair<string, string> entry in env)
        {
            if (string.IsNullOrEmpty(start.EnvironmentVariables[entry.Key]))
                start.EnvironmentVariables[entry.Key] = entry.Value;
        }

        if (string.IsNullOrEmpty(start.EnvironmentVariables["DIARIO_TORETO_TOKEN"]))
        {
            string dpapiToken = TryReadLegacyDpapiToken();
            if (!string.IsNullOrEmpty(dpapiToken))
                start.EnvironmentVariables["DIARIO_TORETO_TOKEN"] = dpapiToken;
        }

        Process process = Process.Start(start);
        if (process == null)
            throw new InvalidOperationException("No se pudo iniciar el diario.");
        return process;
    }

    static string FindProjectDirectory(string exeDir, Dictionary<string, string> env)
    {
        var candidates = new List<string>();
        string configured = GetSetting(env, "DIARIO_PROJECT_DIR");
        if (!string.IsNullOrEmpty(configured))
            candidates.Add(configured);
        candidates.Add(exeDir);
        string parent1 = Directory.GetParent(exeDir.TrimEnd('\\', '/')) != null
            ? Directory.GetParent(exeDir.TrimEnd('\\', '/')).FullName : null;
        if (!string.IsNullOrEmpty(parent1))
        {
            candidates.Add(parent1);
            DirectoryInfo parent2 = Directory.GetParent(parent1);
            if (parent2 != null)
                candidates.Add(parent2.FullName);
        }
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        candidates.Add(Path.Combine(profile, @"Documents\ChatGPT\Diario de decisiones"));

        foreach (string dir in candidates)
        {
            if (!string.IsNullOrEmpty(dir) && File.Exists(Path.Combine(dir, "app.py")))
                return Path.GetFullPath(dir);
        }
        return null;
    }

    static string FindPythonExecutable(string exeDir, string projectDir, Dictionary<string, string> env)
    {
        string configured = GetSetting(env, "DIARIO_PYTHON");
        if (!string.IsNullOrEmpty(configured) && File.Exists(configured))
            return configured;

        string[] portableCandidates = new string[]
        {
            Path.Combine(exeDir, @"python\python.exe"),
            Path.Combine(projectDir, @"python\python.exe"),
            Path.Combine(projectDir, @".venv\Scripts\python.exe")
        };
        foreach (string candidate in portableCandidates)
        {
            if (File.Exists(candidate))
                return candidate;
        }

        string pathVar = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (string entry in pathVar.Split(';'))
        {
            string trimmed = entry.Trim();
            if (trimmed.Length == 0)
                continue;
            try
            {
                string candidate = Path.Combine(trimmed, "python.exe");
                if (File.Exists(candidate) && candidate.IndexOf("WindowsApps", StringComparison.OrdinalIgnoreCase) < 0)
                    return candidate;
            }
            catch (ArgumentException) { }
        }

        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string pythonRoot = Path.Combine(local, @"Programs\Python");
        if (Directory.Exists(pythonRoot))
        {
            string[] dirs = Directory.GetDirectories(pythonRoot, "Python3*");
            Array.Sort(dirs, StringComparer.OrdinalIgnoreCase);
            for (int i = dirs.Length - 1; i >= 0; i--)
            {
                string candidate = Path.Combine(dirs[i], "python.exe");
                if (File.Exists(candidate))
                    return candidate;
            }
        }
        return null;
    }

    static string ResolveWebViewFolder(string exeDir, Dictionary<string, string> env)
    {
        bool portable =
            GetSetting(env, "DIARIO_PORTABLE") == "1" ||
            File.Exists(Path.Combine(exeDir, "app.py")) ||
            Directory.Exists(Path.Combine(exeDir, "data"));
        if (portable)
            return Path.Combine(exeDir, "data", "webview");
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(local, Title, "Ventana");
    }

    static string TryReadLegacyDpapiToken()
    {
        try
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string path = Path.Combine(local, Title, "toreto-token.dpapi");
            if (!File.Exists(path))
                return null;
            string hex = File.ReadAllText(path).Trim();
            if (hex.Length == 0 || hex.Length % 2 != 0)
                return null;
            var encrypted = new byte[hex.Length / 2];
            for (int i = 0; i < encrypted.Length; i++)
                encrypted[i] = Convert.ToByte(hex.Substring(i * 2, 2), 16);
            byte[] clear = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
            try { return Encoding.Unicode.GetString(clear); }
            finally { Array.Clear(clear, 0, clear.Length); }
        }
        catch (Exception)
        {
            return null;
        }
    }

    static Dictionary<string, string> LoadDotEnv(string path)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(path))
            return values;
        foreach (string rawLine in File.ReadAllLines(path, Encoding.UTF8))
        {
            string line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith("#"))
                continue;
            int sep = line.IndexOf('=');
            if (sep <= 0)
                continue;
            string key = line.Substring(0, sep).Trim();
            string val = line.Substring(sep + 1).Trim();
            if (val.Length >= 2 && val[0] == val[val.Length - 1] && (val[0] == '"' || val[0] == '\''))
                val = val.Substring(1, val.Length - 2);
            if (key.Length > 0)
                values[key] = val;
        }
        return values;
    }

    static string GetSetting(Dictionary<string, string> env, string key)
    {
        string processValue = Environment.GetEnvironmentVariable(key);
        if (!string.IsNullOrWhiteSpace(processValue))
            return processValue.Trim();
        string fileValue;
        if (env.TryGetValue(key, out fileValue) && !string.IsNullOrWhiteSpace(fileValue))
            return fileValue.Trim();
        return null;
    }

    static string FirstNonEmpty(params string[] values)
    {
        foreach (string value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
                return value.Trim();
        }
        return null;
    }

    static int ParsePort(string text)
    {
        int port;
        if (!int.TryParse(text, out port) || port < 1 || port > 65535)
            throw new ArgumentException("El puerto configurado no es válido: " + text);
        return port;
    }

    static Uri ParseHttpUri(string text, string errorMessage)
    {
        Uri uri;
        if (!Uri.TryCreate(text, UriKind.Absolute, out uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw new ArgumentException(errorMessage);
        return uri;
    }

    static bool IsPortInUse(int port)
    {
        return Array.Exists(
            IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners(),
            endpoint => endpoint.Port == port);
    }

    static bool IsHealthy(Uri baseUri)
    {
        Uri healthUri = new Uri(baseUri, "/health");
        var request = (HttpWebRequest)WebRequest.Create(healthUri);
        request.Proxy = null;
        request.AllowAutoRedirect = false;
        request.Timeout = 1500;
        request.ReadWriteTimeout = 1500;
        try
        {
            using (var response = (HttpWebResponse)request.GetResponse())
            using (var reader = new StreamReader(response.GetResponseStream()))
            {
                string body = reader.ReadToEnd();
                return response.StatusCode == HttpStatusCode.OK && body.Contains("\"ok\"");
            }
        }
        catch (WebException) { return false; }
        catch (IOException) { return false; }
    }
}


internal sealed class JournalWindow : Form
{
    private readonly Uri home;
    private readonly WebView2 view;

    public JournalWindow(Uri home, string userDataFolder)
    {
        this.home = home;
        Text = "Abriendo Diario de decisiones...";
        ClientSize = new System.Drawing.Size(1050, 780);
        MinimumSize = new System.Drawing.Size(600, 500);
        StartPosition = FormStartPosition.CenterScreen;

        view = new WebView2 { Dock = DockStyle.Fill };
        view.CreationProperties = new CoreWebView2CreationProperties
        {
            UserDataFolder = userDataFolder
        };
        Controls.Add(view);
        Shown += InitializeJournal;
    }

    private async void InitializeJournal(object sender, EventArgs args)
    {
        try
        {
            await view.EnsureCoreWebView2Async();
            var browser = view.CoreWebView2;
            browser.Settings.AreDevToolsEnabled = false;
            browser.Settings.IsStatusBarEnabled = false;
            browser.NavigationStarting += (s, e) =>
            {
                Uri target;
                if (Uri.TryCreate(e.Uri, UriKind.Absolute, out target) &&
                    target.Scheme == home.Scheme && target.Host == home.Host && target.Port == home.Port)
                    return;

                e.Cancel = true;
                OpenSource(e.Uri);
            };
            browser.NewWindowRequested += (s, e) =>
            {
                e.Handled = true;
                OpenSource(e.Uri);
            };
            browser.NavigationCompleted += async (s, e) =>
            {
                if (!e.IsSuccess)
                {
                    ShowError("No se pudo cargar el diario en la ventana.");
                    return;
                }
                try
                {
                    var ready = await browser.ExecuteScriptAsync(
                        "document.title === 'Diario de decisiones' && Boolean(document.querySelector('#import'))");
                    if (ready == "true")
                        Text = "Diario de decisiones";
                    else
                        ShowError("La ventana no encontró la interfaz del diario.");
                }
                catch (Exception error)
                {
                    if (!IsDisposed)
                        ShowError(error.Message);
                }
            };
            browser.Navigate(home.AbsoluteUri);
        }
        catch (Exception error)
        {
            if (!IsDisposed)
                ShowError(error.Message);
        }
    }

    private void ShowError(string message)
    {
        Text = "Diario de decisiones - Error";
        MessageBox.Show(this, message, "Diario de decisiones", MessageBoxButtons.OK, MessageBoxIcon.Error);
        Close();
    }

    private void OpenSource(string address)
    {
        Uri target;
        if (!Uri.TryCreate(address, UriKind.Absolute, out target) ||
            target.Scheme != Uri.UriSchemeHttps || target.Host != "github.com")
            return;
        try
        {
            using (Process.Start(new ProcessStartInfo(target.AbsoluteUri) { UseShellExecute = true })) { }
        }
        catch (Exception error)
        {
            MessageBox.Show(this, error.Message, "Abrir fuente en GitHub", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}
