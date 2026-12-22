using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using WavenVoIP.Models;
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

            // v2.6.7 — só o template aprovado; o botão fica ativo até um envio ser aceito.
            Loaded += (_, _) => btnEnviar.Focus();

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

        // ── v2.6.7 — envio exclusivo do template aprovado; HTTP 200 = "aceito", nunca "entregue" ──

        private bool _enviando, _enviado, _duplicadoConfirmado;
        private string? _externalKey;            // mesma chave nas novas tentativas desta janela
        private string _numeroDuplicado = "";

        private void AtualizarBotao() => btnEnviar.IsEnabled = !_enviando && !_enviado;

        private void MostrarStatus(string texto, Color cor) { txtRetorno.Text = texto; txtRetorno.Foreground = new SolidColorBrush(cor); }

        private static readonly Color Verde = Color.FromRgb(21, 128, 61), Ambar = Color.FromRgb(180, 83, 9), Vermelho = Color.FromRgb(185, 28, 28);

        private async void BtnEnviar_Click(object sender, RoutedEventArgs e) => await EnviarAsync();

        internal async Task EnviarAsync()
        {
            if (_enviando || _enviado) return;
            var numero = WhatsAppService.NormalizarTelefoneParaEnvio(NumeroDestino());

            // Duplicado: mesmo número já teve envio aceito há pouco → exige 2º clique consciente.
            var anterior = WhatsAppLogService.UltimoEnvioAceito(numero, 30);
            if (anterior != null && !(_duplicadoConfirmado && _numeroDuplicado == numero))
            {
                _duplicadoConfirmado = true; _numeroDuplicado = numero;
                MostrarStatus($"⚠ Já foi enviado o template para este número às {anterior.DataHora:HH:mm}" +
                              $"{(string.IsNullOrEmpty(anterior.TicketId) ? "" : $" (ticket {anterior.TicketId})")}. " +
                              "Confira no Waven Chat. Para enviar outro mesmo assim, clique de novo.", Ambar);
                return;
            }

            _enviando = true; AtualizarBotao();
            MostrarStatus("Enviando template aprovado...", Color.FromRgb(100, 116, 139));
            try
            {
                _externalKey ??= WhatsAppService.GerarExternalKey(_tipoEvento);
                MostrarResultado(await WhatsAppService.EnviarTemplateWabaAsync(NumeroDestino(), _tipoEvento, _externalKey));
            }
            catch (Exception ex) { MostrarStatus($"✘ Falha: {ex.Message}", Vermelho); }
            finally { _enviando = false; AtualizarBotao(); }
        }

        internal void MostrarResultado(WhatsAppResultado r)
        {
            switch (r.Status)
            {
                case StatusEnvioWhatsApp.AceitoPelaApi:
                    _enviado = true;
                    var ticket = string.IsNullOrEmpty(r.TicketId) ? "" : $" (ticket {r.TicketId})";
                    MostrarStatus($"⏳ Template aceito pelo Waven Chat{ticket}. Entrega no WhatsApp ainda não confirmada — acompanhe no Waven Chat.", Ambar);
                    break;
                case StatusEnvioWhatsApp.Entregue: _enviado = true; MostrarStatus("✔ Entregue no WhatsApp.", Verde); break;
                case StatusEnvioWhatsApp.Lido:     _enviado = true; MostrarStatus("✔ Lida pelo cliente.", Verde); break;
                default: MostrarStatus($"✘ Falha no envio: {ObterMensagemErro(r.HttpStatusCode, r.Debug)}", Vermelho); break;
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
