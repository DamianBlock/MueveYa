using AppFletesMueve.Services;

namespace AppFletesMueve.Views;

public partial class RecuperarPasswordPage : ContentPage
{
    private readonly UsuarioService _usuarioService;

    public RecuperarPasswordPage(UsuarioService usuarioService)
    {
        InitializeComponent();
        _usuarioService = usuarioService;
    }

    private async void EnviarCodigo_Clicked(object? sender, EventArgs e)
    {
        var resultado = await _usuarioService.SolicitarRecuperacionPasswordAsync(txtEmail.Text);
        await MueveDialog.MostrarAsync(
            this,
            resultado.Success ? "Revisá tu correo" : "No se pudo enviar",
            resultado.Message,
            resultado.Success ? TipoDialogoMueve.Exito : TipoDialogoMueve.Error);
    }

    private async void RestablecerPassword_Clicked(object? sender, EventArgs e)
    {
        if (txtPasswordNueva.Text != txtConfirmarPassword.Text)
        {
            await MueveDialog.MostrarAsync(this, "Contraseñas distintas", "La nueva contraseña y su confirmación deben coincidir.", TipoDialogoMueve.Advertencia);
            return;
        }

        var resultado = await _usuarioService.RestablecerPasswordAsync(
            txtEmail.Text,
            txtCodigo.Text,
            txtPasswordNueva.Text);

        await MueveDialog.MostrarAsync(
            this,
            resultado.Success ? "Contraseña actualizada" : "No se pudo actualizar",
            resultado.Message,
            resultado.Success ? TipoDialogoMueve.Exito : TipoDialogoMueve.Error);
        if (resultado.Success)
            await Navigation.PopAsync();
    }

    private void MostrarPasswordNueva_Clicked(object? sender, EventArgs e)
    {
        txtPasswordNueva.IsPassword = !txtPasswordNueva.IsPassword;
        btnMostrarPasswordNueva.Text = txtPasswordNueva.IsPassword ? "👁" : "🙈";
        SemanticProperties.SetHint(btnMostrarPasswordNueva, txtPasswordNueva.IsPassword
            ? "Mostrar contraseña nueva"
            : "Ocultar contraseña nueva");
    }

    private void MostrarConfirmarPassword_Clicked(object? sender, EventArgs e)
    {
        txtConfirmarPassword.IsPassword = !txtConfirmarPassword.IsPassword;
        btnMostrarConfirmarPassword.Text = txtConfirmarPassword.IsPassword ? "👁" : "🙈";
        SemanticProperties.SetHint(btnMostrarConfirmarPassword, txtConfirmarPassword.IsPassword
            ? "Mostrar contraseña"
            : "Ocultar contraseña");
    }
}
