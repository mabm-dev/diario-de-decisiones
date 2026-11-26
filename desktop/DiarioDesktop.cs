using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using System;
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
    const string Address = "http://127.0.0.1:8000/";

    [STAThread]
    static int Main(string[] args)
    {
        bool check = args.Length == 1 && args[0] == "--check";
        try
        {
            if (check)
                return ReadToken().Length > 0 && IsReady() ? 0 : 1;

            using (var mutex = new Mutex(false, @"Local\DiarioDeDecisiones"))
            {
                try
                {
                    if (!mutex.WaitOne(15000))
                        throw new InvalidOperationException("El diario ya se está iniciando.");
                }
                catch (AbandonedMutexException) { }
                try
                {
                    if (!IsReady())
                    {
                        if (Array.Exists(IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners(),
                            endpoint => endpoint.Port == 8000))
                            throw new InvalidOperationException("El puerto 8000 está ocupado o el diario está atendiendo otra solicitud.");
                        StartJournal();
                        var timer = Stopwatch.StartNew();
                        while (!IsReady())
                        {
                            if (timer.ElapsedMilliseconds >= 12000)
                                throw new InvalidOperationException("El diario no respondió tras iniciarlo.");
                            Thread.Sleep(300);
                        }
                    }

                }
                finally { mutex.ReleaseMutex(); }
            }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new JournalWindow(new Uri(Address)));
            return 0;
        }
        catch (Exception error)
        {
            if (!check)
                MessageBox.Show(error.Message, Title, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 2;
        }
    }

    static void StartJournal()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var project = Path.Combine(profile, @"Documents\ChatGPT\Diario de decisiones");
        var script = Path.Combine(project, "app.py");
        var python = Path.Combine(local, @"Programs\Python\Python312\python.exe");
        if (!File.Exists(script) || !File.Exists(python))
            throw new FileNotFoundException("No se encuentra el proyecto o la instalación de Python del diario.");
        var start = new ProcessStartInfo(python, "\"" + script + "\"")
        {
            WorkingDirectory = project,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        start.EnvironmentVariables["DIARIO_TORETO_URL"] = "https://toreto.tail461237.ts.net";
        start.EnvironmentVariables["DIARIO_TORETO_TOKEN"] = ReadToken();
        using (var process = Process.Start(start))
            if (process == null)
                throw new InvalidOperationException("No se pudo iniciar el diario.");
    }

    static string ReadToken()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var path = Path.Combine(local, Title, "toreto-token.dpapi");
        var hex = File.ReadAllText(path).Trim();
        if (hex.Length == 0 || hex.Length % 2 != 0)
            throw new InvalidDataException("La credencial cifrada de Toreto tiene un formato inválido.");
        var encrypted = new byte[hex.Length / 2];
        for (int i = 0; i < encrypted.Length; i++)
            encrypted[i] = Convert.ToByte(hex.Substring(i * 2, 2), 16);
        var clear = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
        try { return Encoding.Unicode.GetString(clear); }
        finally { Array.Clear(clear, 0, clear.Length); }
    }

    static bool IsReady()
    {
        var request = (HttpWebRequest)WebRequest.Create(Address);
        request.Proxy = null;
        request.AllowAutoRedirect = false;
        request.Timeout = 1000;
        request.ReadWriteTimeout = 1000;
        try
        {
            using (var response = (HttpWebResponse)request.GetResponse())
            using (var reader = new StreamReader(response.GetResponseStream()))
            {
                var text = new char[512];
                var length = reader.ReadBlock(text, 0, text.Length);
                return response.StatusCode == HttpStatusCode.OK &&
                    new string(text, 0, length).Contains("<title>Diario de decisiones</title>");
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

    public JournalWindow(Uri home)
    {
        this.home = home;
        Text = "Abriendo Diario de decisiones...";
        ClientSize = new System.Drawing.Size(1050, 780);
        MinimumSize = new System.Drawing.Size(600, 500);
        StartPosition = FormStartPosition.CenterScreen;

        view = new WebView2 { Dock = DockStyle.Fill };
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        view.CreationProperties = new CoreWebView2CreationProperties
        {
            UserDataFolder = Path.Combine(local, "Diario de decisiones", "Ventana")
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
