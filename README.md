# Spotify para o WigiDash (OpenWigiDashManager)

Plugin do Spotify para o painel WigiDash da G.SKILL, no
[OpenWigiDashManager](https://github.com/OpenWigiDash/OpenWigiDashManager) (.NET 10, SDK 3.2).

## Widgets

| Widget | O que faz |
| --- | --- |
| Tocando agora | Capa, título, artista, barra de tempo (toque para pular), play/pausa, anterior/próxima, volume, aleatório, repetir, curtir, adicionar em playlist, letra, fila e aparelhos. Em tela cheia vira o player completo. Mostra e controla também o que toca no celular ou em outro aparelho |
| Play/Pausa, Próxima, Anterior | Botões soltos, com a capa da música |
| Atalho | Capa de uma playlist, álbum, artista, música ou das Músicas Curtidas. O botão verde toca (de novo pausa); no resto do card abre a tela da playlist como no Spotify (capa, cor da capa, lista numerada com álbum e duração), com ordenar, filtrar por artista, modos lista, compacta e capas, e páginas. No artista mostra playlists, álbuns e singles |
| Aleatório | Liga e desliga a ordem aleatória |
| Letra | Só a letra, sincronizada com a música (LRCLIB) |
| Aparelhos | Mostra onde está tocando (este PC, celular, caixa, TV); toque para passar a música para outro aparelho |
| Jam / QR | QR do convite da Jam (pega o link quando você copia em Convidar → Copiar link), da música tocando ou de um link fixo. Toque no texto para copiar o link |

### Segurar (toque longo)

Nos widgets pequenos, segure o dedo: um anel verde enche e abre em tela cheia um menu com mais ações (fecha no X, em
Fechar ou sozinho depois de 12 s sem toque).

| Widget | Ao segurar |
| --- | --- |
| Tocando agora (tamanho pequeno), Play/Pausa | Curtir, salvar em playlist, fila, aparelhos, aleatório, repetir, letra e abrir o player |
| Atalho | Tocar, tocar na outra ordem (só desta vez), ver as músicas e abrir no Spotify do PC |
| Próxima / Anterior | Adianta ou volta 10 s a cada meio segundo enquanto o dedo segura |
| Aleatório | Aleatório, tocar/pausar e os três modos de repetir |
| Aparelhos | Ver aparelhos, tocar neste PC, tocar/pausar |
| Jam / QR | Copiar o link, QR em tela cheia e trocar entre Jam, música tocando e link fixo |

### Segurar uma música numa lista

Na tela da playlist, do álbum, das Curtidas, do artista e na fila do player, segure uma música para abrir o menu dela:
tocar em seguida (fila), curtir ou tirar das Curtidas, salvar em outra playlist, tirar desta playlist (só nas suas
ou colaborativas), ver a letra (página por página), ir para o artista, ir para o álbum e copiar o link. Num álbum ou
playlist da página do artista: tocar, tocar aleatório, abrir e copiar o link. Fechar o menu volta para a lista.

Nas suas playlists (ou colaborativas), o menu também tem **Mover na playlist**: pro topo, subir uma, descer uma ou
pro fim (só com a ordem da playlist, sem ordenar nem filtrar). E **Selecionar várias**: tocar nas linhas marca e
desmarca, e a barra no alto age em todas de uma vez: marcar todas, salvar em (as que já estão não repetem), curtir,
pôr na fila e tirar daqui (pede confirmação). Voltar sai da seleção.

A **fila** e os **aparelhos** abrem na mesma tela da playlist. Na fila, o cabeçalho mostra a música tocando e quantas
faltam; a lista tem as que já tocaram (apagadas), a atual em verde e as próximas numeradas, em lista, compacta ou capas.
Tocar numa música pula para ela; segurar abre o menu dela e "Selecionar várias" funciona igual. O Spotify não deixa
mudar a ordem nem tirar músicas da fila pelo app de terceiros, por isso não tem mover aqui. Nos aparelhos, tocar num
deles passa a música para lá.

## Conta do Spotify

Sem conta, o plugin já mostra e controla o Spotify deste PC pela mídia do Windows (tocar, pausar, pular, barra de
tempo, volume do app e letra). Com a conta conectada liberam curtir, playlists, fila, aparelhos e atalhos.

Cada pessoa usa o próprio app do Spotify (o Spotify não deixa um app de terceiros servir a todos):

1. Abra o [Developer Dashboard do Spotify](https://developer.spotify.com/dashboard) e clique em **Create app**.
2. Em **Redirect URIs**, cole `http://127.0.0.1:43827/callback`. Marque **Web API** e salve.
3. Em **User Management**, adicione o seu nome e o e-mail da sua conta.
4. Copie o **Client ID** e cole na página do plugin (Loja de plugins → Spotify → Configurar) e clique em **Conectar**.

O token fica criptografado só para o seu usuário do Windows (DPAPI), em `%LOCALAPPDATA%`.

### Premium

O Spotify só aceita comandos de player pela Web API em contas Premium. O plugin descobre sozinho (o Spotify não
informa mais o plano para apps novos): um comando aceito confirma o Premium; a recusa `PREMIUM_REQUIRED` mostra
"Precisa do Spotify Premium" e o plugin para de mandar esses comandos (tenta de novo a cada 10 minutos).

| Sem Premium | Só com Premium |
| --- | --- |
| Tocar, pausar, pular, barra de tempo e volume do Spotify deste PC, letra, curtir, adicionar em playlist, ver fila e aparelhos, QR da Jam | Aleatório, repetir, trocar de aparelho, pular para uma música da fila ou da lista, controlar o celular. Sem Premium os atalhos abrem a playlist no Spotify do PC |

Limites do próprio Spotify: não dá para criar a Jam por programa (o plugin pega o convite copiado), "Mais tocadas"
do artista e as playlists oficiais "This Is" não são liberadas para apps novos, e o iPhone não aceita volume remoto.

## Vários usuários no mesmo PC

Conta, token e cache de capas ficam por usuário do Windows. O volume só mexe no Spotify do seu usuário. A porta do
login (`127.0.0.1:43827`) é uma só no PC: se dois usuários conectarem no mesmo minuto, o segundo recebe um aviso para
esperar.

## Privacidade

- Letras: o título, o artista, o álbum e a duração da música vão para o [LRCLIB](https://lrclib.net).
- Jam: o plugin lê a área de transferência só para achar um link `open.spotify.com/socialsession` ou `spotify.link`
  (este, ele abre para conferir se é uma Jam). Nada é guardado além do link.

## Compilar

```powershell
dotnet test tests/SpotifyPlugin.Tests
dotnet pack SpotifyPlugin.csproj -c Release -o nupkgs
```

O `dotnet pack` gera o pacote de plugin (`packageType` `OpenWigiDashPlugin`, arquivos em `plugin/`). A publicação
no nuget.org é pelo workflow **Release Widget**: uma tag `v1.0.0-preview.1` (ou Run workflow com a versão).

## Licença

MIT. O nome e o logo do Spotify são marcas da Spotify AB; este plugin não é oficial do Spotify.
