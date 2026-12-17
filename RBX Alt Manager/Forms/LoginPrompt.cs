using RBX_Alt_Manager.Classes;
using System;
using System.Drawing;
using System.Windows.Forms;

namespace RBX_Alt_Manager.Forms
{
    /// <summary>
    /// Окно «Добавить аккаунт». Логин и пароль подставляются в форму входа встроенного
    /// браузера (WebView2). Кнопка «Через браузер» открывает то же окно без подстановки:
    /// челленджи, двухшаговую проверку и passkey пользователь проходит сам.
    /// </summary>
    internal sealed class LoginPrompt : Form
    {
        private readonly BorderedTextBox LoginBox = new BorderedTextBox();
        private readonly BorderedTextBox PasswordBox = new BorderedTextBox();
        private readonly Label Notice = new Label();

        /// <summary>Открыть окно входа без подстановки логина и пароля.</summary>
        public bool ViaBrowser { get; private set; }

        public string Username => LoginBox.Text.Trim();
        public string Password => PasswordBox.Text;

        public LoginPrompt(string PrefillUsername = "")
        {
            Text = "Добавить аккаунт";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(330, 236);

            int Y = 16;

            Controls.Add(new Label { Text = "Логин, e-mail или телефон", Left = 16, Top = Y, AutoSize = true });
            Y += 21;

            LoginBox.Left = 16;
            LoginBox.Top = Y;
            LoginBox.Width = 298;
            LoginBox.Text = PrefillUsername ?? "";
            Controls.Add(LoginBox);
            Y += 32;

            Controls.Add(new Label { Text = "Пароль", Left = 16, Top = Y, AutoSize = true });
            Y += 21;

            PasswordBox.Left = 16;
            PasswordBox.Top = Y;
            PasswordBox.Width = 298;
            PasswordBox.UseSystemPasswordChar = true;
            Controls.Add(PasswordBox);
            Y += 30;

            Notice.Left = 16;
            Notice.Top = Y;
            Notice.Width = 298;
            Notice.Height = 34;
            Notice.Text = "Вход откроется в окне встроенного браузера. Если Роблокс попросит " +
                          "проверку или код из письма — сделайте это в окне.";
            Controls.Add(Notice);
            Y += 44;

            Button Add = new Button
            {
                Text = "Добавить",
                Left = 16,
                Top = Y,
                Width = 104,
                DialogResult = DialogResult.OK,
            };

            Button Browser = new Button
            {
                Text = "Через браузер",
                Left = 126,
                Top = Y,
                Width = 110,
            };

            Button Cancel = new Button
            {
                Text = "Отмена",
                Left = 242,
                Top = Y,
                Width = 72,
                DialogResult = DialogResult.Cancel,
            };

            // Enter — добавить, Esc — отмена. Проверяем здесь же: пустое поле не должно
            // закрывать окно, иначе Enter в пустой форме означает «ничего не произошло».
            Add.Click += (s, e) =>
            {
                if (Username.Length == 0) { Notice.Text = "Сначала логин."; LoginBox.Focus(); DialogResult = DialogResult.None; return; }
                if (Password.Length == 0) { Notice.Text = "Сначала пароль."; PasswordBox.Focus(); DialogResult = DialogResult.None; return; }
            };

            Browser.Click += (s, e) =>
            {
                ViaBrowser = true;
                DialogResult = DialogResult.OK;
            };

            Controls.Add(Add);
            Controls.Add(Browser);
            Controls.Add(Cancel);

            AcceptButton = Add;
            CancelButton = Cancel;

            this.Rescale();
            ApplyTheme();
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);

            try { AccountManager.SetDarkBar(Handle); } catch { }
        }

        /// <summary>Как в остальных окнах программы — палитра берётся из ThemeEditor.</summary>
        public void ApplyTheme()
        {
            BackColor = ThemeEditor.FormsBackground;
            ForeColor = ThemeEditor.FormsForeground;

            foreach (Control control in Controls)
            {
                if (control is Button b)
                {
                    b.FlatStyle = ThemeEditor.ButtonStyle;
                    b.FlatAppearance.BorderColor = ThemeEditor.ButtonsBorder;
                    control.BackColor = ThemeEditor.ButtonsBackground;
                    control.ForeColor = ThemeEditor.ButtonsForeground;
                }
                else if (control is BorderedTextBox tb)
                {
                    tb.BorderColor = ThemeEditor.TextBoxesBorder;
                    control.BackColor = ThemeEditor.TextBoxesBackground;
                    control.ForeColor = ThemeEditor.TextBoxesForeground;
                }
                else if (control is Label)
                {
                    control.BackColor = ThemeEditor.LabelTransparent ? Color.Transparent : ThemeEditor.LabelBackground;
                    control.ForeColor = ThemeEditor.LabelForeground;
                }
            }
        }
    }
}
