using GPhotosSync.Data;
using GPhotosSync.Services;

namespace GPhotosSync.Forms;

public class GoogleLoginForm : Form
{
    private readonly GooglePhotosEngine _photosEngine;
    private readonly Label _lblStatus;
    private readonly Button _btnDone;
    private readonly Button _btnCancel;
    private readonly string? _loginHintEmail;

    public bool LoginSucceeded { get; private set; }

    public GoogleLoginForm(GooglePhotosEngine photosEngine, string? loginHintEmail = null)
    {
        _photosEngine = photosEngine;
        _loginHintEmail = string.IsNullOrWhiteSpace(loginHintEmail) ? null : loginHintEmail.Trim();
        _photosEngine.ClearConfirmedSessionAccountEmail();

        Text = "Přihlášení k účtu Google Photos";
        Icon = IconGenerator.AppIcon;
        Width = 540;
        Height = 250;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        Font = new Font("Segoe UI", 9.5f);
        BackColor = Color.White;

        _lblStatus = new Label
        {
            Text = "Otevírám výchozí prohlížeč pro přihlášení ke Google Photos...",
            Location = new Point(22, 20),
            Size = new Size(480, 120),
            ForeColor = Color.FromArgb(30, 50, 90)
        };

        _btnDone = new Button
        {
            Text = "✓ Hotovo – Jsem přihlášen(a)",
            Location = new Point(166, 154),
            Size = new Size(225, 36),
            BackColor = Color.FromArgb(26, 115, 232),
            ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat,
            Cursor = Cursors.Hand,
            Enabled = true
        };
        _btnDone.FlatAppearance.BorderSize = 0;
        _btnDone.Click += (_, _) =>
        {
            LoginSucceeded = true;
            _photosEngine.IsKnownLoggedIn = false;
            DialogResult = DialogResult.OK;
            Close();
        };

        _btnCancel = new Button
        {
            Text = "Storno",
            Location = new Point(403, 154),
            Size = new Size(95, 36)
        };
        _btnCancel.Click += (_, _) =>
        {
            LoginSucceeded = false;
            DialogResult = DialogResult.Cancel;
            Close();
        };

        Controls.Add(_lblStatus);
        Controls.Add(_btnDone);
        Controls.Add(_btnCancel);

        Load += (_, _) => OpenDefaultBrowserLogin();
    }

    private void OpenDefaultBrowserLogin()
    {
        try
        {
            var loginUrl = "https://accounts.google.com/ServiceLogin?service=lh2&continue=https://photos.google.com/";
            if (_loginHintEmail != null)
            {
                loginUrl += "&Email=" + Uri.EscapeDataString(_loginHintEmail);
            }

            _photosEngine.OpenDefaultBrowserForLogin(loginUrl);

            var extHint = _photosEngine.IsExtensionConnected
                ? "Rozšíření prohlížeče je připojeno."
                : "Ujistěte se, že máte ve výchozím prohlížeči nahrané rozšíření Google Photos Sync Bridge.";

            _lblStatus.Text =
                "Ve vašem výchozím prohlížeči (Chrome, Edge, Brave…) se otevřela stránka Google.\n\n" +
                "1. Přihlaste se ke svému účtu Google a počkejte, až se načte Google Photos.\n" +
                $"2. {extHint}\n" +
                "3. Poté klikněte na tlačítko „Hotovo – Jsem přihlášen(a)“.";
        }
        catch (Exception ex)
        {
            Logger.Warn($"Nepodařilo se otevřít výchozí prohlížeč: {ex.Message}");
            _lblStatus.Text =
                "Nepodařilo se automaticky otevřít výchozí prohlížeč:\n" + ex.Message +
                "\n\nOtevřete prosím https://photos.google.com ručně, přihlaste se a klikněte na „Hotovo“.";
        }
    }
}
