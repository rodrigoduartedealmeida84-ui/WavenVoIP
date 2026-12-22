using System;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using WavenVoIP.Services;

namespace WavenVoIP.Views
{
    public partial class WhatsAppMessageWindow : Window
    {
        private readonly string _tipoEvento;
        private readonly string _numeroOriginal;

        public WhatsAppMessageWindow(string numero, string mensagemPadrao = "", string tipoEvento = "manual", string nome = "")
        {
            InitializeComponent();
            _tipoEvento    = tipoEvento;
            _numeroOriginal = numero;

            // v2.6.5 — mensagem de texto pronta (nome do operador logado), totalmente editável
            txtMensagem.Text = string.IsNullOrWhiteSpace(mensagemPadrao)
                ? WhatsAppService.MontarMensagemPadrao(WhatsAppService.NomeOperadorLogado(SipConfig.CarregarSalva()))
                : mensagemPadrao;
            txtMensagem.TextChanged += (_, _) => btnEnviar.IsEnabled = !string.IsNullOrWhiteSpace(txtMensagem.Text);
            Loaded += (_, _) => { txtMensagem.Focus(); txtMensagem.CaretIndex = txtMensagem.Text.Length; };

            var temNome = !string.IsNullOrWhiteSpace(nome);

            if (temNome)
            {
                panelContatoNome.Visibility  = Visibility.Visible;
                panelNumeroManual.Visibility = Visibility.Collapsed;

                txtNomeContato.Text   = nome;
                txtAvatarInicial.Text = ObterInicial(nome);

                var normalizado = WhatsAppService.NormalizarTelefoneParaEnvio(numero);
                txtNumeroFormatado.Text   = FormatarTelefoneDisplay(normalizado);
                txtNumeroNormalizado.Text = "Será enviado para: " + normalizado;
            }
            else
            {
                panelContatoNome.Visibility  = Visibility.Collapsed;
                panelNumeroManual.Visibility = Visibility.Visible;

                txtNumero.Text = WhatsAppService.RemoverPrefixoRota(numero);
                AtualizarNumeroNormalizado();
                txtNumero.TextChanged += (_, _) => AtualizarNumeroNormalizado();
            }
        }

        private void AtualizarNumeroNormalizado()
        {
            try
            {
                var n = WhatsAppService.NormalizarTelefoneParaEnvio(txtNumero.Text);
                if (!WhatsAppService.DestinoValido(n))
                {
                    txtNumeroNormalizado.Text       = "Número inválido. Informe DDD + número.";
                    txtNumeroNormalizado.Foreground = new SolidColorBrush(Color.FromRgb(185, 28, 28));
                    return;
                }
                txtNumeroNormalizado.Text       = "Será enviado para: " + n;
                txtNumeroNormalizado.Foreground = new SolidColorBrush(Color.FromRgb(22, 163, 74));
            }
            catch
            {
                txtNumeroNormalizado.Text       = "Informe o número com DDD.";
                txtNumeroNormalizado.Foreground = new SolidColorBrush(Color.FromRgb(185, 28, 28));
            }
        }

        private string NumeroDestino() => panelNumeroManual.Visibility == Visibility.Visible ? txtNumero.Text : _numeroOriginal;

        // v2.6.5 — um clique envia a mensagem revisada (a própria janela é a confirmação).
        private async void BtnEnviar_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(txtMensagem.Text)) return;
            btnEnviar.IsEnabled   = false;
            panelJanela24h.Visibility = Visibility.Collapsed;
            txtRetorno.Text       = "Enviando mensagem...";
            txtRetorno.Foreground = (Brush)FindResource("MutedBrush");
            try
            {
                var resultado = await WhatsAppService.EnviarTextoAsync(NumeroDestino(), txtMensagem.Text, _tipoEvento);
                if (resultado.Sucesso)
                {
                    txtRetorno.Text       = "✔ Mensagem enviada pelo WhatsApp.";
                    txtRetorno.Foreground = new SolidColorBrush(Color.FromRgb(21, 128, 61));
                    _enviado = true;
                }
                else if (resultado.ForaDaJanela24h)
                {
                    // Nunca envia o template sozinho: mostra a restrição e deixa o operador decidir.
                    panelJanela24h.Visibility = Visibility.Visible;
                    panelJanela24h.UpdateLayout();
                    panelJanela24h.BringIntoView();
                    txtRetorno.Text       = "Mensagem não enviada: fora da janela de 24 h do WhatsApp.";
                    txtRetorno.Foreground = new SolidColorBrush(Color.FromRgb(180, 83, 9));
                }
                else
                {
                    txtRetorno.Text       = $"✘ {ObterMensagemErro(resultado.HttpStatusCode, resultado.Debug)}";
                    txtRetorno.Foreground = new SolidColorBrush(Color.FromRgb(185, 28, 28));
                }
            }
            catch (Exception ex)
            {
                txtRetorno.Text       = $"✘ {ex.Message}";
                txtRetorno.Foreground = new SolidColorBrush(Color.FromRgb(185, 28, 28));
            }
            finally
            {
                btnEnviar.IsEnabled = !_enviado && !string.IsNullOrWhiteSpace(txtMensagem.Text);
            }
        }

        private bool _enviado;

        // Template aprovado: só com clique explícito do operador, depois do aviso das 24 h.
        private async void BtnEnviarTemplate_Click(object sender, RoutedEventArgs e)
        {
            btnEnviarTemplate.IsEnabled = false;
            btnEnviar.IsEnabled = false;
            txtRetorno.Text       = "Enviando template aprovado...";
            txtRetorno.Foreground = (Brush)FindResource("MutedBrush");
            try
            {
                var resultado = await WhatsAppService.EnviarTemplateWabaAsync(NumeroDestino(), _tipoEvento);
                if (resultado.Sucesso)
                {
                    panelJanela24h.Visibility = Visibility.Collapsed;
                    txtRetorno.Text       = "✔ Template enviado. Aguarde o cliente responder para enviar mensagens livres.";
                    txtRetorno.Foreground = new SolidColorBrush(Color.FromRgb(21, 128, 61));
                    _enviado = true;
                }
                else
                {
                    txtRetorno.Text       = $"✘ {ObterMensagemErro(resultado.HttpStatusCode, resultado.Debug)}";
                    txtRetorno.Foreground = new SolidColorBrush(Color.FromRgb(185, 28, 28));
                    btnEnviarTemplate.IsEnabled = true;
                }
            }
            catch (Exception ex)
            {
                txtRetorno.Text       = $"✘ {ex.Message}";
                txtRetorno.Foreground = new SolidColorBrush(Color.FromRgb(185, 28, 28));
                btnEnviarTemplate.IsEnabled = true;
            }
            finally
            {
                btnEnviar.IsEnabled = !_enviado && !string.IsNullOrWhiteSpace(txtMensagem.Text);
            }
        }

        private static string ObterMensagemErro(int httpCode, string debug)
        {
            if (httpCode == 0 && debug.Contains("timeout", StringComparison.OrdinalIgnoreCase))
                return "API Waven Chat indisponível (timeout). Verifique a conexão.";
            if (httpCode == 0 && !string.IsNullOrWhiteSpace(debug))
                return debug;

            return httpCode switch
            {
                401  => "Token inválido ou expirado. Verifique o Bearer Token em Configurações.",
                404  => "Canal ou endpoint inválido. Verifique a URL da API em Configurações.",
                429  => "Limite de envio atingido. Aguarde antes de tentar novamente.",
                500  => "Erro interno da API Waven Chat. Tente novamente em alguns instantes.",
                >= 500 => $"Erro interno da API (HTTP {httpCode}). Tente novamente.",
                _    => $"Falha no envio (HTTP {httpCode}). {debug}"
            };
        }

        private void BtnCancelar_Click(object sender, RoutedEventArgs e) => Close();

        private static string ObterInicial(string nome)
        {
            var partes = nome.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (partes.Length >= 2)
                return $"{char.ToUpper(partes[0][0])}{char.ToUpper(partes[1][0])}";
            if (partes.Length == 1 && partes[0].Length > 0)
                return char.ToUpper(partes[0][0]).ToString();
            return "?";
        }

        private static string FormatarTelefoneDisplay(string numero)
        {
            var d = new string(numero.Where(char.IsDigit).ToArray());
            if (d.StartsWith("55") && d.Length > 10) d = d[2..];
            return d.Length switch
            {
                11 => $"({d[..2]}) {d[2..7]}-{d[7..]}",
                10 => $"({d[..2]}) {d[2..6]}-{d[6..]}",
                _  => numero
            };
        }
    }
}
