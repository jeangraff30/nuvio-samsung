# Nuvio TV — Samsung Tizen 9 / 10 Native (`v0.1.1`)

Cliente **nativo em C# / .NET + DALi (`Tizen.NUI` + `Tizen.Multimedia.MediaPlayer`)** para **Samsung Smart TVs (Tizen 9.0 / API Level 12 e Tizen 10.0+)**, com interface cinema moderna, renderizador nativo `libass` ARMv7 para legendas estilizadas e pacote `.tpk` pronto para instalação via **Apps2Samsung** ou `sdb`.

---

## Status de Funcionalidades

| Funcionalidade | Status |
| :--- | :---: |
| Conta Nuvio (Supabase Sync), Perfis e Login por QR Code | ✅ Funcionando |
| Addons Stremio, Catálogos, Busca, Descobrir e Coleções | ✅ Funcionando |
| Debrid Direto (TorBox, Real-Debrid e Premiumize) | ✅ Funcionando |
| Home, Tela de Detalhes e Detalhes de Elenco/Pessoa | ✅ Funcionando |
| Player 4K Hardware (AVPlay) + Controle Remoto Samsung | ✅ Funcionando |
| Legendas Avançadas (`libass` ASS/SSA, SRT/VTT, Auto-Sync, Filtro SDH) | ✅ Funcionando |
| Trakt e Simkl (Sync + Scrobble) | ✅ Funcionando |
| Skip Intro / Recap / Outro (IntroDB, AniSkip, Anime-Skip) | ✅ Funcionando |
| Trailers no Player Nativo (YouTube InnerTube) | ✅ Funcionando |
| Guia Parental, "Ainda está assistindo?", Próximo Episódio e Pós-Filme | ✅ Funcionando |
| Modo Ambiente / Protetor de Tela | ✅ Funcionando |
| Tradução / Idioma da Interface (`pt-BR`, `en`, `es`) | ✅ Funcionando |
| Calendário de Lançamentos | 🚧 Em falta |
| MDBList | 🚧 Em falta |
| Aviso de Atualização no App | 🚧 Em falta |
| Plex / Emby / Jellyfin | 🚧 Em falta |
| Watch Together | 🚧 Em falta |
| Motor MPV / FFmpeg Software / Hi10p em software | ❌ Inviável |
| Auto Frame Rate Switching (AFR 23.976/24 Hz) | ❌ Inviável |
| Blu-ray BDMV / PGS / DTS-HD / TrueHD e DSP PCM (NightMode / AudioDelay) | ❌ Inviável |
| P2P Torrent e Usenet locais embarcados no app | ❌ Inviável |
| Auto-instalação de `.tpk` dentro do app e Smart Hub Channels | ❌ Inviável |

---

## Estrutura do Projeto

```text
├── .github/workflows/release.yml   # CI/CD: testes, build Tizen .tpk e publicação automática em Releases
├── src/
│   ├── Nuvio.Tizen.Core/           # Lógica pura .NET (Addons, Auth, Debrid, TMDB, Tracking, Subtitles, Localization)
│   │   └── Localization/Strings/   # Traduções JSON (pt-BR.json, en.json, es.json)
│   ├── Nuvio.Tizen.Poc/            # App DALi/NUI Tizen 9/10 (UI modularizada, PocMainShell.*.cs, Player)
│   └── native/nuvio_ass/           # Código C + script de cross-compile ARMv7 da biblioteca libnuvio_ass.so
├── tests/Nuvio.Tizen.Core.Tests/   # Testes unitários xUnit (Addons, Debrid, Auth, Legendas, i18n, Proxy, LAN)
└── out/                            # Pacote .tpk compilado localmente (ignorado no Git)
```

---

## Como Contribuir com Traduções

Todos os textos da interface estão separados em arquivos JSON embarcados em:

```text
src/Nuvio.Tizen.Core/Localization/Strings/
├── pt-BR.json
├── en.json
└── es.json
```

Para adicionar um novo idioma:
1. Copie `en.json` para `<codigo>.json` (ex.: `fr.json`, `de.json`, `it.json`).
2. Traduza os valores mantendo os placeholders `{0}`, `{1}`, etc.
3. Registre o novo idioma em `L.SupportedLanguages` em `src/Nuvio.Tizen.Core/Localization/AppStrings.cs`.
4. Rode `dotnet test` — o teste `LocalizationTests` valida automaticamente paridade de chaves e placeholders.

---

## Como Compilar Localmente

### Pré-requisitos
- **.NET 8 SDK** + workload Tizen (`dotnet workload install tizen`)

### Chaves opcionais (`local.tizen.props`)
Crie um arquivo `local.tizen.props` na raiz do repositório (**ignorado pelo `.gitignore`**) caso queira embutir chaves padrão no build:

```xml
<Project>
  <PropertyGroup>
    <NuvioSupabaseUrl>https://seu-projeto.supabase.co</NuvioSupabaseUrl>
    <NuvioSupabaseAnonKey>sua-publishable-key</NuvioSupabaseAnonKey>
    <NuvioTmdbApiKey>sua-tmdb-api-key</NuvioTmdbApiKey>
    <NuvioTraktClientId>seu-trakt-client-id</NuvioTraktClientId>
    <NuvioTraktClientSecret>seu-trakt-client-secret</NuvioTraktClientSecret>
    <NuvioSimklClientId>seu-simkl-client-id</NuvioSimklClientId>
    <NuvioAnimeSkipClientId>seu-animeskip-client-id</NuvioAnimeSkipClientId>
  </PropertyGroup>
</Project>
```

### Build & Testes
```bash
dotnet test NuvioTizen.sln -c Release
dotnet build src/Nuvio.Tizen.Poc/Nuvio.Tizen.Poc.csproj -c Release
```

O `.tpk` será gerado em:
```text
src/Nuvio.Tizen.Poc/bin/Release/net6.0-tizen9.0/com.nuvio.tv.tizen-0.1.1.tpk
```

---

## Instalação na Samsung TV (Apps2Samsung)

1. Na TV Samsung (Tizen 9/10), abra **Apps**, digite **`12345`** no controle remoto, ative o **Developer Mode**, informe o IP do PC/celular e reinicie a TV.
2. Baixe o `.tpk` na aba **Releases** do GitHub.
3. Instale via **Apps2Samsung** (ou `sdb install com.nuvio.tv.tizen-0.1.1.tpk`).

---

## Créditos

- **[Nuvio / NuvioTV](https://nuvio.tv)** — Projeto original que inspira a arquitetura, protocolos de sincronização, experiência de streaming, addons e player deste cliente.
- **Nuvio Native Legacy** — Base de referência técnica, integrações de metadados/sync e convenções que tornaram possível a portabilidade nativa para Samsung Tizen.
- **[libass](https://github.com/libass/libass)** — Renderizador nativo de legendas ASS/SSA compilado para ARMv7 no Tizen.
