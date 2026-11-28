using Microsoft.Maui.Controls.Shapes;

namespace AppFletesMueve.Views;

public enum TipoDialogoMueve
{
    Informacion,
    Exito,
    Advertencia,
    Error
}

/// <summary>
/// Diálogos visuales reutilizables de MUEVE. Se muestran como páginas modales
/// para evitar la apariencia nativa distinta de cada versión de Android.
/// </summary>
public static class MueveDialog
{
    public static async Task MostrarAsync(
        Page pagina,
        string titulo,
        string mensaje,
        TipoDialogoMueve tipo = TipoDialogoMueve.Informacion,
        string textoBoton = "Entendido")
    {
        var dialogo = new MueveDialogPage(titulo, mensaje, tipo, textoBoton, null);
        await pagina.Navigation.PushModalAsync(dialogo, false);
        await dialogo.Resultado;
    }

    public static async Task<bool> ConfirmarAsync(
        Page pagina,
        string titulo,
        string mensaje,
        string confirmar = "Continuar",
        string cancelar = "Cancelar",
        TipoDialogoMueve tipo = TipoDialogoMueve.Advertencia)
    {
        var dialogo = new MueveDialogPage(titulo, mensaje, tipo, confirmar, cancelar);
        await pagina.Navigation.PushModalAsync(dialogo, false);
        return await dialogo.Resultado;
    }

    public static async Task<string?> SeleccionarAsync(
        Page pagina,
        string titulo,
        IEnumerable<string> opciones,
        string cancelar = "Volver",
        string? mensaje = null,
        TipoDialogoMueve tipo = TipoDialogoMueve.Advertencia)
    {
        var dialogo = new MueveSeleccionDialogPage(titulo, mensaje, opciones, cancelar, tipo);
        await pagina.Navigation.PushModalAsync(dialogo, false);
        return await dialogo.Resultado;
    }

    public static async Task<string?> PedirTextoAsync(
        Page pagina,
        string titulo,
        string mensaje,
        string confirmar = "Confirmar",
        string cancelar = "Cancelar",
        string? placeholder = null,
        int maxLength = 0,
        Keyboard? teclado = null,
        TipoDialogoMueve tipo = TipoDialogoMueve.Informacion)
    {
        var dialogo = new MueveEntradaDialogPage(
            titulo, mensaje, confirmar, cancelar, placeholder, maxLength, teclado, tipo);
        await pagina.Navigation.PushModalAsync(dialogo, false);
        return await dialogo.Resultado;
    }
}

internal sealed class MueveDialogPage : ContentPage
{
    private readonly TaskCompletionSource<bool> _resultado =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _cerrado;

    public Task<bool> Resultado => _resultado.Task;

    public MueveDialogPage(
        string titulo,
        string mensaje,
        TipoDialogoMueve tipo,
        string textoConfirmar,
        string? textoCancelar)
    {
        NavigationPage.SetHasNavigationBar(this, false);
        BackgroundColor = Color.FromArgb("#92000000");
        Padding = new Thickness(24);

        var estilo = Estilo(tipo);
        var icono = new Border
        {
            BackgroundColor = estilo.FondoIcono,
            StrokeThickness = 0,
            HeightRequest = 54,
            WidthRequest = 54,
            StrokeShape = new RoundRectangle { CornerRadius = new CornerRadius(27) },
            Content = new Label
            {
                Text = estilo.Icono,
                TextColor = estilo.Color,
                FontSize = 27,
                FontFamily = "OpenSansSemibold",
                HorizontalTextAlignment = TextAlignment.Center,
                VerticalTextAlignment = TextAlignment.Center
            }
        };

        var contenido = new VerticalStackLayout
        {
            Spacing = 12,
            Children =
            {
                icono,
                new Label
                {
                    Text = titulo,
                    FontSize = 21,
                    FontFamily = "OpenSansSemibold",
                    TextColor = Color.FromArgb("#1F2937"),
                    LineBreakMode = LineBreakMode.WordWrap
                },
                new Label
                {
                    Text = mensaje,
                    FontSize = 14,
                    FontFamily = "OpenSansRegular",
                    TextColor = Color.FromArgb("#4B5563"),
                    LineHeight = 1.35
                },
                CrearAcciones(textoConfirmar, textoCancelar, estilo.Color)
            }
        };

        var tarjeta = new Border
        {
            BackgroundColor = Colors.White,
            Stroke = Color.FromArgb("#F3F4F6"),
            StrokeThickness = 1,
            StrokeShape = new RoundRectangle { CornerRadius = new CornerRadius(26) },
            Padding = 24,
            MaximumWidthRequest = 380,
            HorizontalOptions = LayoutOptions.Center,
            VerticalOptions = LayoutOptions.Center,
            Content = contenido
        };

        Content = new Grid { Children = { tarjeta } };
    }

    private View CrearAcciones(string textoConfirmar, string? textoCancelar, Color colorPrincipal)
    {
        var confirmar = new Button
        {
            Text = textoConfirmar,
            BackgroundColor = colorPrincipal,
            TextColor = Colors.White,
            FontFamily = "OpenSansSemibold",
            FontSize = 14,
            CornerRadius = 14,
            HeightRequest = 48,
            Margin = new Thickness(0, 10, 0, 0)
        };
        confirmar.Clicked += async (_, _) => await CerrarAsync(true);

        if (string.IsNullOrWhiteSpace(textoCancelar))
            return confirmar;

        var cancelar = new Button
        {
            Text = textoCancelar,
            BackgroundColor = Colors.White,
            TextColor = Color.FromArgb("#4B5563"),
            BorderColor = Color.FromArgb("#D1D5DB"),
            BorderWidth = 1,
            FontFamily = "OpenSansSemibold",
            FontSize = 14,
            CornerRadius = 14,
            HeightRequest = 48,
            Margin = new Thickness(0, 10, 0, 0)
        };
        cancelar.Clicked += async (_, _) => await CerrarAsync(false);

        var botones = new Grid
        {
            ColumnDefinitions = new ColumnDefinitionCollection { new(GridLength.Star), new(GridLength.Star) },
            ColumnSpacing = 10
        };
        botones.Add(cancelar, 0, 0);
        botones.Add(confirmar, 1, 0);
        return botones;
    }

    protected override bool OnBackButtonPressed()
    {
        _ = CerrarAsync(false);
        return true;
    }

    private async Task CerrarAsync(bool confirmar)
    {
        if (_cerrado)
            return;

        _cerrado = true;
        try
        {
            if (Navigation.ModalStack.Contains(this))
                await Navigation.PopModalAsync(false);
        }
        finally
        {
            _resultado.TrySetResult(confirmar);
        }
    }

    private static (string Icono, Color Color, Color FondoIcono) Estilo(TipoDialogoMueve tipo) => tipo switch
    {
        TipoDialogoMueve.Exito => ("✓", Color.FromArgb("#15803D"), Color.FromArgb("#DCFCE7")),
        TipoDialogoMueve.Advertencia => ("!", Color.FromArgb("#C2410C"), Color.FromArgb("#FFEDD5")),
        TipoDialogoMueve.Error => ("×", Color.FromArgb("#B91C1C"), Color.FromArgb("#FEE2E2")),
        _ => ("i", Color.FromArgb("#1565C0"), Color.FromArgb("#DBEAFE"))
    };
}

internal sealed class MueveSeleccionDialogPage : ContentPage
{
    private readonly TaskCompletionSource<string?> _resultado =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _cerrado;

    public Task<string?> Resultado => _resultado.Task;

    public MueveSeleccionDialogPage(
        string titulo,
        string? mensaje,
        IEnumerable<string> opciones,
        string textoCancelar,
        TipoDialogoMueve tipo)
    {
        NavigationPage.SetHasNavigationBar(this, false);
        BackgroundColor = Color.FromArgb("#92000000");
        Padding = new Thickness(24);

        var (icono, color, fondoIcono) = Estilo(tipo);
        var contenido = new VerticalStackLayout { Spacing = 10 };
        contenido.Add(new Border
        {
            BackgroundColor = fondoIcono,
            StrokeThickness = 0,
            HeightRequest = 50,
            WidthRequest = 50,
            StrokeShape = new RoundRectangle { CornerRadius = new CornerRadius(25) },
            Content = new Label
            {
                Text = icono,
                TextColor = color,
                FontSize = 25,
                FontFamily = "OpenSansSemibold",
                HorizontalTextAlignment = TextAlignment.Center,
                VerticalTextAlignment = TextAlignment.Center
            }
        });
        contenido.Add(new Label { Text = titulo, FontSize = 20, FontFamily = "OpenSansSemibold", TextColor = Color.FromArgb("#1F2937") });
        if (!string.IsNullOrWhiteSpace(mensaje))
            contenido.Add(new Label { Text = mensaje, FontSize = 14, FontFamily = "OpenSansRegular", TextColor = Color.FromArgb("#4B5563") });

        var lista = new VerticalStackLayout { Spacing = 8, Margin = new Thickness(0, 4, 0, 2) };
        foreach (var opcion in opciones.Where(o => !string.IsNullOrWhiteSpace(o)))
        {
            var valor = opcion;
            var boton = new Button
            {
                Text = valor,
                BackgroundColor = Colors.White,
                TextColor = Color.FromArgb("#374151"),
                BorderColor = Color.FromArgb("#E5E7EB"),
                BorderWidth = 1,
                FontFamily = "OpenSansSemibold",
                FontSize = 14,
                CornerRadius = 14,
                HeightRequest = 46
            };
            boton.Clicked += async (_, _) => await CerrarAsync(valor);
            lista.Add(boton);
        }
        contenido.Add(new ScrollView { Content = lista, MaximumHeightRequest = 260 });

        var cancelar = new Button
        {
            Text = textoCancelar,
            BackgroundColor = Colors.White,
            TextColor = Color.FromArgb("#4B5563"),
            BorderColor = Color.FromArgb("#D1D5DB"),
            BorderWidth = 1,
            FontFamily = "OpenSansSemibold",
            FontSize = 14,
            CornerRadius = 14,
            HeightRequest = 46,
            Margin = new Thickness(0, 4, 0, 0)
        };
        cancelar.Clicked += async (_, _) => await CerrarAsync(null);
        contenido.Add(cancelar);

        Content = new Grid
        {
            Children =
            {
                new Border
                {
                    BackgroundColor = Colors.White,
                    Stroke = Color.FromArgb("#F3F4F6"),
                    StrokeThickness = 1,
                    StrokeShape = new RoundRectangle { CornerRadius = new CornerRadius(26) },
                    Padding = 24,
                    MaximumWidthRequest = 380,
                    HorizontalOptions = LayoutOptions.Center,
                    VerticalOptions = LayoutOptions.Center,
                    Content = contenido
                }
            }
        };
    }

    protected override bool OnBackButtonPressed()
    {
        _ = CerrarAsync(null);
        return true;
    }

    private async Task CerrarAsync(string? opcion)
    {
        if (_cerrado)
            return;

        _cerrado = true;
        try
        {
            if (Navigation.ModalStack.Contains(this))
                await Navigation.PopModalAsync(false);
        }
        finally
        {
            _resultado.TrySetResult(opcion);
        }
    }

    private static (string Icono, Color Color, Color FondoIcono) Estilo(TipoDialogoMueve tipo) => tipo switch
    {
        TipoDialogoMueve.Exito => ("✓", Color.FromArgb("#15803D"), Color.FromArgb("#DCFCE7")),
        TipoDialogoMueve.Advertencia => ("!", Color.FromArgb("#C2410C"), Color.FromArgb("#FFEDD5")),
        TipoDialogoMueve.Error => ("×", Color.FromArgb("#B91C1C"), Color.FromArgb("#FEE2E2")),
        _ => ("i", Color.FromArgb("#1565C0"), Color.FromArgb("#DBEAFE"))
    };
}

internal sealed class MueveEntradaDialogPage : ContentPage
{
    private readonly TaskCompletionSource<string?> _resultado =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Entry _entrada;
    private bool _cerrado;

    public Task<string?> Resultado => _resultado.Task;

    public MueveEntradaDialogPage(
        string titulo,
        string mensaje,
        string textoConfirmar,
        string textoCancelar,
        string? placeholder,
        int maxLength,
        Keyboard? teclado,
        TipoDialogoMueve tipo)
    {
        NavigationPage.SetHasNavigationBar(this, false);
        BackgroundColor = Color.FromArgb("#92000000");
        Padding = new Thickness(24);

        var (icono, color, fondoIcono) = Estilo(tipo);
        _entrada = new Entry
        {
            Placeholder = placeholder,
            MaxLength = maxLength > 0 ? maxLength : int.MaxValue,
            Keyboard = teclado ?? Keyboard.Default,
            FontFamily = "OpenSansSemibold",
            FontSize = 20,
            TextColor = Color.FromArgb("#1F2937"),
            PlaceholderColor = Color.FromArgb("#9CA3AF"),
            HorizontalTextAlignment = TextAlignment.Center,
            HeightRequest = 52
        };

        var confirmar = new Button
        {
            Text = textoConfirmar,
            BackgroundColor = color,
            TextColor = Colors.White,
            FontFamily = "OpenSansSemibold",
            FontSize = 14,
            CornerRadius = 14,
            HeightRequest = 48
        };
        confirmar.Clicked += async (_, _) => await CerrarAsync(_entrada.Text?.Trim());

        var cancelar = new Button
        {
            Text = textoCancelar,
            BackgroundColor = Colors.White,
            TextColor = Color.FromArgb("#4B5563"),
            BorderColor = Color.FromArgb("#D1D5DB"),
            BorderWidth = 1,
            FontFamily = "OpenSansSemibold",
            FontSize = 14,
            CornerRadius = 14,
            HeightRequest = 48
        };
        cancelar.Clicked += async (_, _) => await CerrarAsync(null);

        var acciones = new Grid
        {
            ColumnDefinitions = new ColumnDefinitionCollection { new(GridLength.Star), new(GridLength.Star) },
            ColumnSpacing = 10
        };
        acciones.Add(cancelar, 0, 0);
        acciones.Add(confirmar, 1, 0);

        Content = new Grid
        {
            Children =
            {
                new Border
                {
                    BackgroundColor = Colors.White,
                    Stroke = Color.FromArgb("#F3F4F6"),
                    StrokeThickness = 1,
                    StrokeShape = new RoundRectangle { CornerRadius = new CornerRadius(26) },
                    Padding = 24,
                    MaximumWidthRequest = 380,
                    HorizontalOptions = LayoutOptions.Center,
                    VerticalOptions = LayoutOptions.Center,
                    Content = new VerticalStackLayout
                    {
                        Spacing = 12,
                        Children =
                        {
                            new Border
                            {
                                BackgroundColor = fondoIcono,
                                StrokeThickness = 0,
                                HeightRequest = 50,
                                WidthRequest = 50,
                                StrokeShape = new RoundRectangle { CornerRadius = new CornerRadius(25) },
                                Content = new Label
                                {
                                    Text = icono,
                                    TextColor = color,
                                    FontSize = 25,
                                    FontFamily = "OpenSansSemibold",
                                    HorizontalTextAlignment = TextAlignment.Center,
                                    VerticalTextAlignment = TextAlignment.Center
                                }
                            },
                            new Label { Text = titulo, FontSize = 20, FontFamily = "OpenSansSemibold", TextColor = Color.FromArgb("#1F2937") },
                            new Label { Text = mensaje, FontSize = 14, FontFamily = "OpenSansRegular", TextColor = Color.FromArgb("#4B5563"), LineHeight = 1.35 },
                            new Border
                            {
                                BackgroundColor = Color.FromArgb("#F9FAFB"),
                                Stroke = Color.FromArgb("#E5E7EB"),
                                StrokeShape = new RoundRectangle { CornerRadius = new CornerRadius(14) },
                                Padding = new Thickness(10, 0),
                                Content = _entrada
                            },
                            acciones
                        }
                    }
                }
            }
        };

        Loaded += (_, _) => _entrada.Focus();
    }

    protected override bool OnBackButtonPressed()
    {
        _ = CerrarAsync(null);
        return true;
    }

    private async Task CerrarAsync(string? valor)
    {
        if (_cerrado)
            return;

        _cerrado = true;
        try
        {
            if (Navigation.ModalStack.Contains(this))
                await Navigation.PopModalAsync(false);
        }
        finally
        {
            _resultado.TrySetResult(valor);
        }
    }

    private static (string Icono, Color Color, Color FondoIcono) Estilo(TipoDialogoMueve tipo) => tipo switch
    {
        TipoDialogoMueve.Exito => ("✓", Color.FromArgb("#15803D"), Color.FromArgb("#DCFCE7")),
        TipoDialogoMueve.Advertencia => ("!", Color.FromArgb("#C2410C"), Color.FromArgb("#FFEDD5")),
        TipoDialogoMueve.Error => ("×", Color.FromArgb("#B91C1C"), Color.FromArgb("#FEE2E2")),
        _ => ("i", Color.FromArgb("#1565C0"), Color.FromArgb("#DBEAFE"))
    };
}
