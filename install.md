# Instalacja SoftwareFactory.v2 na VPS OVH — Ubuntu 24.04 LTS

Instrukcja dotyczy **świeżego VPS-a z Ubuntu 24.04 LTS (`noble`), najlepiej `amd64`**, i fabryki z tego katalogu. Fabryka, panel i generowane aplikacje działają na tym samym VPS-ie. Panel jest dostępny **wyłącznie przez tunel SSH**. Fabryka przygotowuje lokalne uruchomienia aplikacji, nie publiczny hosting produkcyjny.

Orientacyjnie wybierz **4 vCPU, 8 GB RAM i 80 GB SSD** na start. Dla równoległych agentów, większych buildów i Chromium rozsądne jest 16 GB RAM. To zalecenie, nie sztywny wymóg. Potrzebny jest ruch wychodzący HTTPS do repozytoriów pakietów, npm, NuGet, Docker Hub i dostawcy modelu, a opcjonalnie do Snyk i Context7. Nie otwieraj publicznie portów aplikacji ani bazy.

| Gdzie | Co robisz |
|---|---|
| **Lokalnie** | Zarządzasz kluczem SSH, wysyłasz źródła, otwierasz tunel i przeglądarkę. |
| **VPS — administrator** | Instalujesz pakiety i usługę `systemd`. Konto z obrazu OVH to często `ubuntu`, ale użyj loginu wskazanego dla Twojego VPS-a. |
| **VPS — `factory`** | Budujesz i uruchamiasz fabrykę, logujesz Pi, uruchamiasz skany. `factory` nie dostaje `sudo`. |

## 1. OVH i dostęp SSH

1. W panelu OVHcloud wybierz VPS → instalacja systemu → **Ubuntu 24.04 LTS**. Reinstalacja usuwa dane z dysku: nie wykonuj jej na działającym VPS-ie bez kopii. Jeśli kreator pozwala, dodaj **klucz publiczny** SSH już podczas instalacji. Zanotuj adres IP, port SSH i login z panelu/wiadomości OVH.
2. Na swoim komputerze, w PowerShellu albo terminalu Linux/macOS:

   ```sh
   ssh-keygen -t ed25519 -a 64 -f "$HOME/.ssh/ovh_factory"
   ```

   Ustaw hasło chroniące klucz. Do OVH przekazujesz tylko `ovh_factory.pub`. `ovh_factory` to klucz prywatny: nie wklejaj go do czatu ani nie kopiuj na VPS.
3. Jeśli OVH nie wgrał klucza, pierwsze logowanie wykonaj samodzielnie w prywatnym terminalu za pomocą tymczasowego hasła lub konsoli OVH. Dodaj zawartość **jednej linii z `.pub`** do `~/.ssh/authorized_keys` właściwego konta SSH. Na VPS:

   ```bash
   umask 077
   mkdir -p ~/.ssh
   chmod 700 ~/.ssh
   nano ~/.ssh/authorized_keys  # dopisz klucz publiczny, nie usuwaj działających kluczy
   chmod 600 ~/.ssh/authorized_keys
   ```

   Przed zaakceptowaniem pierwszego połączenia porównaj odcisk klucza hosta z odciskiem uzyskanym z zaufanej konsoli OVH. W konsoli VPS: `sudo ssh-keygen -lf /etc/ssh/ssh_host_ed25519_key.pub -E sha256`. Po zmianie odcisku SSH najpierw wyjaśnij przyczynę; nie wyłączaj sprawdzania klucza hosta.
4. **Lokalnie**, w drugim terminalu, sprawdź logowanie kluczem. Zastąp `ubuntu` i `IP_VPS` swoimi wartościami. Przy innym porcie dodaj `-p PORT` do `ssh` (`-P PORT` do `scp`).

   ```sh
   ssh -i "$HOME/.ssh/ovh_factory" -o IdentitiesOnly=yes ubuntu@IP_VPS
   ```

   Zostaw pierwszą sesję otwartą do chwili potwierdzenia drugiej. Przy SSH spoza standardowego portu lub zmianach firewalla miej dostęp do konsoli awaryjnej OVH. Jeśli konfigurujesz UFW lub firewall OVH, dopuść najpierw **faktyczny port SSH** z zaufanego adresu/range operatora, dopiero potem włącz blokadę ruchu przychodzącego. Nie wystawiaj `5097`, `5080`, `5173` ani `5432`. Nie polegaj wyłącznie na UFW dla portów publikowanych przez Docker — używaj wiązania `127.0.0.1`.

### Instalacja z pomocą AI przez SSH

Podaj asystentowi **adres, port, login SSH i ścieżkę do lokalnego klucza**, ale **nie podawaj hasła SSH, hasła sudo, klucza prywatnego, kodów MFA ani tokenów dostawcy**. Jeżeli klucz ma hasło, dodaj go samodzielnie do lokalnego `ssh-agent` albo otwórz sesję SSH ręcznie. Nie włączaj `ssh -A` (przekazywania agenta). Asystent z terminalem i dostępem do sieci może wykonać kontrolę połączenia bez interakcji:

```sh
ssh -o BatchMode=yes -o StrictHostKeyChecking=yes -i "$HOME/.ssh/ovh_factory" ubuntu@IP_VPS 'id; hostname; uname -m'
```

`BatchMode=yes` nie pyta o hasło. Gdy połączenie nie działa, zaloguj się samodzielnie i sprawdź klucz; nie obchodź kontroli SSH. Przy pracy z AI potwierdzaj osobno polecenia `sudo`, modyfikację zapory/usług i operacje na danych. Konto `ubuntu` z bezhasłowym sudo daje możliwość administracji całym VPS-em — w takim przypadku ogranicz automatyzację do jawnie zaakceptowanych bloków albo wykonaj je sam. Logowanie Pi, MFA, zapis tokenu Snyk i pierwsze hasło panelu obsłuż **osobiście w terminalu bez rejestrowania sesji**. Jeśli asystent nie ma zdalnego terminala, poniższe bloki wykonasz ręcznie.

Przykład polecenia dla asystenta:

> Zainstaluj SoftwareFactory.v2 według `install.md` na `ubuntu@IP_VPS` przez mój lokalny klucz SSH. Zacznij od kontroli systemu, zasobów i istniejących usług bez zmian. Przed każdym blokiem `sudo` pokaż polecenia do zatwierdzenia. Nie podglądaj poświadczeń i nie uruchamiaj sprintu. Zatrzymaj się przy logowaniu Pi i generowaniu hasła panelu; podaj mi dokładny blok do wykonania w prywatnym terminalu. Nie otwieraj portów poza SSH i nie usuwaj istniejących danych.

## 2. Pakiety systemowe, .NET 10, Node.js

**VPS — administrator.** Najpierw potwierdź system i miejsce na dysku:

```bash
. /etc/os-release
printf 'System: %s / %s\n' "$PRETTY_NAME" "$VERSION_CODENAME"
dpkg --print-architecture
free -h
df -h /
```

Dalsze repozytoria zakładają `noble`. Jeśli VPS ma inną wersję Ubuntu, dopasuj instrukcje producentów zamiast wklejać cały blok. Na nowym VPS:

```bash
sudo apt-get update
sudo apt-get upgrade
sudo apt-get install -y ca-certificates curl gnupg git rsync jq unzip util-linux tmux dotnet-sdk-10.0
git --version
dotnet --list-sdks
dotnet --list-runtimes
command -v setsid
```

Spodziewaj się SDK `10.0.x` i runtime `Microsoft.AspNetCore.App 10.0.x`. Sam runtime nie wystarczy do kompilacji fabryki i aplikacji. Jeśli APT nie znajduje SDK, sprawdź aktualne repozytoria Ubuntu i [oficjalną instrukcję .NET dla Ubuntu 24.04](https://learn.microsoft.com/dotnet/core/install/linux-ubuntu-install#ubuntu-2404); nie mieszaj źródeł pakietów .NET z różnych dystrybucji. Jeśli aktualizacja wymaga restartu (`/var/run/reboot-required`), wykonaj go na tym etapie, zanim uruchomisz fabrykę.

**Opcjonalnie — UFW na świeżym VPS-ie:** po sprawdzeniu logowania kluczem, z otwartą pierwszą sesją i dostępem do konsoli OVH. Wstaw rzeczywisty port SSH i adres operatora (podany adres jest tylko przykładem). Jeśli VPS ma już zaporę lub inne usługi, najpierw przejrzyj reguły; nie resetuj ich.

```bash
(
  set -e
  SSH_PORT=22
  OPERATOR_CIDR='203.0.113.10/32'   # ZASTĄP swoim adresem lub zaufaną siecią
  if [ "$OPERATOR_CIDR" = '203.0.113.10/32' ]; then
    echo 'Nie zmieniam zapory: najpierw wpisz swój adres.' >&2
    exit 1
  fi
  sudo apt-get install -y ufw
  sudo ufw status verbose
  sudo ufw allow from "$OPERATOR_CIDR" to any port "$SSH_PORT" proto tcp
  sudo ufw default deny incoming
  sudo ufw default allow outgoing
  sudo ufw enable
  sudo ufw status numbered
)
```

Natychmiast sprawdź nową sesję SSH, zanim zamkniesz poprzednią. Jeśli używasz firewalla OVH lub łączysz się po IPv6, zachowaj zgodność reguł i adresów. Nie dodawaj wyjątków dla panelu, aplikacji ani bazy.

Zainstaluj **Node.js 24 LTS** i npm (Pi 1.7.0 wymaga co najmniej Node 22.19; wersja 24 jest wspólna dla Pi i panelu). Tu używamy podpisanego repozytorium APT NodeSource, a nie skryptu `curl | sudo bash`:

```bash
(
  set -euo pipefail
  sudo install -d -m 0755 /etc/apt/keyrings
  node_key=$(mktemp)
  trap 'rm -f "$node_key"' EXIT
  curl -fsSL https://deb.nodesource.com/gpgkey/nodesource-repo.gpg.key -o "$node_key"
  sudo gpg --dearmor --yes --output /etc/apt/keyrings/nodesource.gpg "$node_key"
  sudo chmod 0644 /etc/apt/keyrings/nodesource.gpg
  printf 'deb [signed-by=/etc/apt/keyrings/nodesource.gpg] https://deb.nodesource.com/node_24.x nodistro main\n' |
    sudo tee /etc/apt/sources.list.d/nodesource.list >/dev/null
  sudo apt-get update
  apt-cache policy nodejs
  sudo apt-get install -y nodejs
  node --version
  npm --version
)
```

Jeśli pobranie klucza lub APT się nie powiodło, zatrzymaj się i usuń przyczynę. Nie pomijaj weryfikacji podpisów. Gdy masz już `node`/`npm` z innego źródła, sprawdź `command -v node` i konflikty pakietów zamiast usuwać narzędzia używane przez inne usługi. Ten wariant zapewnia Node w `/usr/bin`, w `PATH` usługi panelu.

Utwórz konto robocze (tylko raz) i katalogi:

```bash
sudo adduser --disabled-password --gecos '' factory
sudo install -d -m 0755 /opt/softwarefactory
sudo install -d -o factory -g factory -m 0750 \
  /opt/softwarefactory/SoftwareFactory.v2 /opt/softwarefactory/panel
id factory
```

## 3. Docker Engine

**VPS — administrator.** Wymagany dla PostgreSQL zarządzanego przez fabrykę i niektórych testów. Jeśli masz już działający Docker, sprawdź jego wersję, kontekst i istniejące kontenery. **Nie usuwaj pakietów, wolumenów ani `/var/lib/docker` według instrukcji dla świeżej maszyny.** Dla nowego VPS użyj [oficjalnej instrukcji Docker Engine for Ubuntu](https://docs.docker.com/engine/install/ubuntu/):

```bash
sudo install -d -m 0755 /etc/apt/keyrings
sudo curl -fsSL https://download.docker.com/linux/ubuntu/gpg -o /etc/apt/keyrings/docker.asc
sudo chmod 0644 /etc/apt/keyrings/docker.asc
sudo tee /etc/apt/sources.list.d/docker.sources >/dev/null <<EOF_DOCKER
Types: deb
URIs: https://download.docker.com/linux/ubuntu
Suites: noble
Components: stable
Architectures: $(dpkg --print-architecture)
Signed-By: /etc/apt/keyrings/docker.asc
EOF_DOCKER
sudo apt-get update
sudo apt-get install -y docker-ce docker-ce-cli containerd.io docker-buildx-plugin docker-compose-plugin
sudo systemctl enable --now docker
sudo docker version
sudo docker compose version
```

**Decyzja o uprawnieniach:** członkostwo w grupie `docker` na standardowym silniku jest praktycznie równoznaczne z uprawnieniami roota. Wybierz je tylko na **dedykowanym VPS-ie dla zaufanych operatorów**. Brak `sudo` dla `factory` nie znosi tego ryzyka. Nie używaj `chmod 666 /var/run/docker.sock`, nie wystawiaj demona na TCP. Jeżeli nie potrzebujesz Dockera, pomiń przydział grupy i test Docker. Rootless Docker to inny wariant i wymaga osobnej konfiguracji gniazda oraz testów w tej samej usłudze systemd.

```bash
sudo usermod -aG docker factory
sudo -iu factory id
sudo -iu factory docker info --format '{{.OSType}}'
sudo -iu factory docker pull postgres:17-alpine
```

`docker info` ma pokazać `linux`. Jeśli `factory` już był zalogowany, otwórz nową sesję; usługa uruchomiona wcześniej wymaga ponownego startu po zmianie grup. Obraz `postgres:17-alpine` jest także używany przez test `doctor --docker`. Nie uruchamiaj osobnej publicznej bazy na porcie 5432 — fabryka sama dobiera port loopback dla aplikacji, które deklarują zarządzany PostgreSQL.

## 4. Wgraj źródła fabryki

Potrzebujesz aktualnego katalogu `SoftwareFactory.v2`, w tym `factory/factory.json`, `factory/agents/`, `factory/extensions/`, `factory/orchestrator/` i `control-panel/`. Nie przenoś wygenerowanych plików Windows (`bin`, `obj`, `node_modules`, `.artifacts`), projektów ani sekretów w pakiecie świeżej instalacji. Jeśli korzystasz z własnego repozytorium, pobierz/zarchiwizuj wybrany commit i użyj tej samej ścieżki docelowej. Nie wymaga to publikowania prywatnego repozytorium ani zapisywania hasła w URL.

**Lokalnie — PowerShell**, gdy źródła są w `C:\RepoSD\SD.SoftwareFactory\SoftwareFactory.v2`:

```powershell
$parent = 'C:\RepoSD\SD.SoftwareFactory'
$archive = Join-Path $env:TEMP 'softwarefactory-v2-src.tgz'
$tar = Join-Path $env:SystemRoot 'System32\tar.exe'
& $tar -czf $archive `
  --exclude='*/.git' --exclude='*/.vs' --exclude='*/.artifacts' `
  --exclude='*/bin' --exclude='*/obj' --exclude='*/node_modules' --exclude='*/dist' `
  --exclude='*/.secrets' --exclude='*/.env*' --exclude='*/.pi' --exclude='*/.npmrc' `
  --exclude='SoftwareFactory.v2/factory/projects' --exclude='SoftwareFactory.v2/factory/workspaces' `
  -C $parent SoftwareFactory.v2
if ($LASTEXITCODE -ne 0) { throw 'Tworzenie paczki nie powiodło się.' }
& $tar -tf $archive | Select-String 'factory/(projects|workspaces)/|/\.secrets/|/\.env|/node_modules/'
```

Ostatnie polecenie nie powinno zwrócić żadnych ścieżek. Obejrzyj listę `& $tar -tf $archive` i upewnij się, że nie ma też innych niestandardowych plików z sekretami. Na Linux/macOS użyj tych samych wykluczeń w `tar`, z `\` zamiast znaku kontynuacji PowerShell i ze swoją ścieżką `-C`. Wyślij paczkę:

```powershell
scp -i "$HOME/.ssh/ovh_factory" $archive ubuntu@IP_VPS:softwarefactory-v2-src.tgz
```

**VPS — administrator.** Poniższe rozpakowanie dotyczy **pustego** katalogu. Jeśli fabryka już jest zainstalowana, przejdź do aktualizacji i nie nadpisuj konfiguracji ani danych:

```bash
sudo ls -la /opt/softwarefactory/SoftwareFactory.v2
sudo install -o factory -g factory -m 0600 "$HOME/softwarefactory-v2-src.tgz" /opt/softwarefactory/source-upload.tgz
sudo -iu factory tar -xzf /opt/softwarefactory/source-upload.tgz --no-same-owner \
  --strip-components=1 -C /opt/softwarefactory/SoftwareFactory.v2
sudo -iu factory test -f /opt/softwarefactory/SoftwareFactory.v2/factory/factory.json
```

## 5. Pi.dev, model, Context7, Snyk

**VPS — jako `factory`** (z konta administratora: `sudo -iu factory`). Nie instaluj Pi pod kontem `root`. Dla przewidywalnego `PATH` i wersji instalujemy pakiet z npm w `~/.local`. Testowana wersja Pi to **1.7.0**; przypięcie samego pakietu npm nie przypina wszystkich zależności przechodnich. Oficjalny [instalator Pi](https://pi.dev/) to alternatywa; jeśli go używasz, sprawdź faktyczną lokalizację `pi` i `node` dla systemd.

```bash
umask 077
mkdir -p "$HOME/.local/bin"
export PATH="$HOME/.local/bin:$PATH"
grep -qxF 'export PATH="$HOME/.local/bin:$PATH"' "$HOME/.profile" ||
  printf '\nexport PATH="$HOME/.local/bin:$PATH"\n' >> "$HOME/.profile"
npm install --global --prefix "$HOME/.local" --ignore-scripts @earendil-works/pi-coding-agent@1.7.0
command -v pi
pi --version
```

### Logowanie do dostawcy — wykonaj osobiście

Potrzebujesz działającego konta i modelu obsługiwanego przez Pi; samo zainstalowanie Pi nie daje dostępu do modeli. Zostań zalogowany jako `factory`. Na SSH wygodny jest CLI z trybem bez przeglądarki. Dla OpenAI (dla innego dostawcy zmień identyfikator):

```bash
pi auth login openai --no-browser
```

Opcje zależą od dostawcy: otwórz pokazaną stronę w **lokalnej** przeglądarce, użyj kodu urządzenia lub wklej URL przekierowania do Pi **tylko gdy Pi o to poprosi**. Nie otwieraj publicznego portu na callback. Gdy logowanie subskrypcją nie działa na VPS-ie, alternatywą jest klucz API (może mieć odrębne rozliczenie):

```bash
pi auth login openai --api-key
```

Klucz wpisz w pytaniu Pi (bez echa), nie jako argument polecenia. Możesz też uruchomić `pi` w interaktywnym terminalu SSH i użyć `/login`, a następnie `/model`. Po zalogowaniu `pi auth check --provider openai` pomaga sprawdzić lokalną konfigurację. Katalog `~/.pi/agent/` może zawierać klucze i tokeny; nigdy nie pokazuj jego zawartości AI ani nie używaj komend `print-api-key` lub `print-bearer-token` w logach instalacji. Samo `doctor` nie sprawdza uwierzytelnienia modelu.

### Konfiguracja fabryki i narzędzia opcjonalne

```bash
cd /opt/softwarefactory/SoftwareFactory.v2
bash ./factory.sh init --root "$PWD/factory"
nano factory/factory.json
```

- `piExecutable: "pi"`, `piCliPath: null`, `nodeExecutable: "node"` pasują do powyższej instalacji. Zastąp ewentualne ścieżki Windows. `provider` i `model` możesz zostawić jako `null`, żeby użyć ustawień Pi użytkownika `factory`, lub wpisać **istniejącą parę identyfikatorów** wybraną w Pi. Gdy ustawiasz `provider`, ustaw także `model`. Nie wpisuj do tego JSON-a żadnego sekretu.
- Na pierwszy przebieg ustaw `allowUnattendedStart: false` i rozważ `maxParallelDevelopers: 1` lub `2`. Limity sprintów i prób nie są twardym budżetem w USD. Ustaw limity po stronie dostawcy modelu, jeśli są dostępne.
- **Context7**: `context7Enabled: true` udostępnia dokumentację publiczną agentom. Nie instaluj oddzielnego MCP ani nie włączaj wszystkich MCP Pi. Dostęp anonimowy może mieć limit. Jeśli używasz `CONTEXT7_API_KEY`, ustaw go w prywatnym środowisku procesu fabryki; dla systemd dopisz go przez `sudoedit` w chronionym pliku środowiskowym z sekcji 7. Nie wysyłaj prywatnego kodu, danych klientów ani logów do Context7.
- **Snyk**: opcjonalnie zainstaluj [oficjalny Snyk CLI](https://github.com/snyk/cli) jako `factory`:

  ```bash
  npm install --global --prefix "$HOME/.local" snyk
  snyk --version
  ```

  Zaloguj się do panelu jako administrator i w **Ustawienia → Snyk** zapisz token konta Snyk uprawnionego do skanowania. Alternatywa: `snyk auth` pod kontem `factory`. `SNYK_TOKEN` ze środowiska ma pierwszeństwo przed zapisem panelu. Domyślne `codeQuality.snykMode: "report"` raportuje wynik lub problem, nie blokując wdrożenia; `"required"` wymaga poprawnego czystego skanu, `"disabled"` go wyłącza.

Fabryka wymaga Git 2.38 lub nowszego na ścieżce `PATH` konta `factory`. Polecenie `doctor` sprawdza wersję Git. Orkiestrator tworzy osobny katalog roboczy dla każdej próby implementacji i używa `git merge-tree --write-tree` do łączenia zmian. Lokalne repozytorium `factory/projects/<projekt>/.factory/source.git` przechowuje historię także po usunięciu katalogów roboczych. Uwzględnij je w kopiach zapasowych.

Sprawdź narzędzia bez uruchamiania modeli.

```bash
bash ./factory.sh doctor
# Jeśli skonfigurowano Docker i wcześniej pobrano postgres:17-alpine:
bash ./factory.sh doctor --docker
```

Jeżeli chcesz sprawdzić faktyczne połączenie z modelem, **ten krok może kosztować tokeny**. Po świadomej zgodzie, nadal jako `factory`:

```bash
pi --no-session --no-mcp --no-extensions --no-tools -p 'Odpowiedz tylko: OK'
```

## 6. Zbuduj panel, przygotuj CLI, utwórz konta

**VPS — `factory`:**

```bash
cd /opt/softwarefactory/SoftwareFactory.v2
npm --prefix control-panel/web ci
npm --prefix control-panel/web run build
dotnet publish control-panel/Api/FactoryControl.Api.csproj -c Release \
  --artifacts-path .artifacts/control-panel -o .artifacts/control-panel/panel
rsync -a .artifacts/control-panel/panel/ /opt/softwarefactory/panel/
test -f /opt/softwarefactory/panel/wwwroot/index.html
node factory/cli-bootstrap.mjs
```

`cli-bootstrap.mjs` wypisuje absolutną ścieżkę do `SoftwareFactory.Cli.dll`, z hashem wersji. Nie uruchamia modelu. `wwwroot/` musi być obok `FactoryControl.Api.dll`. Nie używaj serwera Vite jako publicznego panelu.

**W prywatnym terminalu, jako `factory`**, przed uruchomieniem systemd:

```bash
FACTORY_ROOT=/opt/softwarefactory/SoftwareFactory.v2/factory \
  dotnet /opt/softwarefactory/panel/FactoryControl.Api.dll --initialize-accounts
```

Pierwsze uruchomienie wypisze hasło `admin` i jednorazowy kod rejestracyjny. Zapisz hasło w menedżerze haseł, nie w zrzucie ekranu, poleceniu dla AI ani w `journald`. Nie pomijaj tego kroku na świeżej instalacji. Hasło zmienisz w panelu; nowe kody można tworzyć w **Ustawienia → Konta i rejestracja**. Użycie `--reset-admin-password` lub `--reset-invite` w tym samym prywatnym poleceniu pozwala odzyskać dostęp bez uruchamiania serwera. Reset hasła unieważnia starsze sesje administratora.

### Opcjonalnie: Chromium do testów przeglądarkowych

Panel i Pi nie wymagają Chromium do uruchomienia. Jeśli chcesz uruchamiać testy Playwright panelu, po `npm ci` **jako `factory`** sprawdź zależności systemowe dla wersji przypiętej w repozytorium:

```bash
cd /opt/softwarefactory/SoftwareFactory.v2/control-panel/web
npx --no-install playwright install-deps --dry-run chromium
```

Gdy symulacja wypisze brakujące pakiety, przejrzyj listę i z konta administratora zainstaluj je przez `sudo apt-get install --no-install-recommends NAZWY_PAKIETÓW`, wstawiając rzeczywiste nazwy. Nie uruchamiaj kodu npm jako root. Następnie **jako `factory`** pobierz binaria przeglądarki i uruchom opcjonalny test panelu (używa atrap modelu i osobnego katalogu testowego):

```bash
cd /opt/softwarefactory/SoftwareFactory.v2/control-panel/web
npx --no-install playwright install chromium
PANEL_TEST_API_DLL=/opt/softwarefactory/panel/FactoryControl.Api.dll PANEL_TEST_BROWSER=1 npm run smoke
```

Aplikacje wygenerowane przez fabrykę mogą mieć własne wymagania i inną wersję Playwright; instaluj tylko wersję wynikającą z ich lockfile. Nie uruchamiaj fabryki ani testów jako root.

## 7. Panel jako usługa systemd

**VPS — administrator** (`exit`, jeśli jesteś w `sudo -iu factory`). Wygeneruj ścieżkę CLI. Poniższy zapis pliku stosuj **tylko przy pierwszej instalacji**; przy aktualizacji użyj `sudoedit /etc/softwarefactory-panel.env` i zmień tylko potrzebne wartości:

```bash
CLI=$(sudo -iu factory bash -c 'cd /opt/softwarefactory/SoftwareFactory.v2 && node factory/cli-bootstrap.mjs')
test -f "$CLI" && printf '%s\n' "$CLI"
```

Sprawdź, że polecenie zwróciło istniejący `SoftwareFactory.Cli.dll` z `/opt/softwarefactory/SoftwareFactory.v2/.artifacts/factory-cli/`. Dopiero wtedy:

```bash
if sudo test -e /etc/softwarefactory-panel.env; then
  echo 'Plik środowiskowy już istnieje. Zaktualizuj go przez sudoedit, bez nadpisywania sekretów.'
else
  sudo install -o root -g root -m 0600 /dev/null /etc/softwarefactory-panel.env
  printf '%s\n' \
    'FACTORY_ROOT=/opt/softwarefactory/SoftwareFactory.v2/factory' \
    'FACTORY_PANEL_PORT=5097' \
    "FACTORY_CLI_DLL=$CLI" | sudo tee /etc/softwarefactory-panel.env >/dev/null
fi
```

`FACTORY_CLI_DLL` włącza sterowanie projektami. Jeśli chcesz tryb tylko do odczytu, usuń tę linię — logowanie nadal jest wymagane. Opcjonalny `CONTEXT7_API_KEY` dopisz samodzielnie przez `sudoedit`, bez udostępniania pliku w logach. Plik ładuje systemd, nie jest to skrypt do `source`; zmienne usługi nie pojawiają się automatycznie w ręcznej sesji `factory`.

Przed instalacją przeczytaj dostarczony plik `.service`: ma używać `User=factory`, `Group=factory`, `HOME=/home/factory`, `PATH` z `~/.local/bin`, katalogu `/opt/softwarefactory/panel` i `/usr/bin/dotnet`. Jeśli któraś ścieżka u Ciebie jest inna, dostosuj ją przed uruchomieniem. Upewnij się, że krok inicjalizacji kont już wykonano.

```bash
sudo install -o root -g root -m 0644 \
  /opt/softwarefactory/SoftwareFactory.v2/control-panel/deploy/softwarefactory-panel.service \
  /etc/systemd/system/softwarefactory-panel.service
sudo systemctl daemon-reload
sudo systemctl enable --now softwarefactory-panel
sudo systemctl status softwarefactory-panel --no-pager
curl --fail --silent --show-error http://127.0.0.1:5097/api/health
ss -ltn 'sport = :5097'
```

Oczekiwany wynik to `{"status":"ok"}` i nasłuch tylko `127.0.0.1:5097`. Nie ustawiaj `0.0.0.0`, nie twórz publicznego reverse proxy do tego panelu. Logi usługi: `sudo journalctl -u softwarefactory-panel -n 80 --no-pager`. Przed udostępnieniem wycinka usuń dane projektów i sekrety.

## 8. Otwórz panel i aplikacje przez tunel SSH

**Lokalnie**, zostaw osobny terminal otwarty:

```sh
ssh -N -o ExitOnForwardFailure=yes -i "$HOME/.ssh/ovh_factory" -L 127.0.0.1:5097:127.0.0.1:5097 ubuntu@IP_VPS
```

Otwórz <http://127.0.0.1:5097> i zaloguj się jako `admin`. Gdy lokalny port 5097 jest zajęty, zmień tylko port po stronie klienta: `-L 127.0.0.1:15097:127.0.0.1:5097` i otwórz `http://127.0.0.1:15097`.

Adresy aplikacji w panelu, np. `127.0.0.1:5173`, wskazują na porty **VPS-a**. Żeby otworzyć je lokalnie, dodaj do sesji odpowiednie przekierowania. Poniższe porty są przykładem (frontend 5173 i backend 5080); użyj adresów swojego projektu:

```sh
ssh -N -o ExitOnForwardFailure=yes -i "$HOME/.ssh/ovh_factory" -L 127.0.0.1:5097:127.0.0.1:5097 -L 127.0.0.1:5173:127.0.0.1:5173 -L 127.0.0.1:5080:127.0.0.1:5080 ubuntu@IP_VPS
```

Najpierw zamknij stary tunel, jeśli zajmuje port 5097. Jeśli backend jest używany tylko przez proxy frontendu na serwerze, nie musisz osobno przekierowywać portu backendu. Nie tuneluj bazy do codziennej pracy panelu. Zamknięcie tunelu nie zatrzymuje usługi ani zleceń wystartowanych z panelu. Jeżeli SSH policy blokuje forwarding, administrator powinien dopuścić **lokalne przekierowanie tylko dla zaufanego operatora** albo skorzystać z innej prywatnej ścieżki; nie zastępuj tunelu publicznym panelem.

## 9. Pierwszy projekt i utrzymanie

W panelu sprawdź **Nowy projekt**. Samo utworzenie projektu bez opcji startu nie uruchamia modeli. Alternatywnie **jako `factory`**:

```bash
cd /opt/softwarefactory/SoftwareFactory.v2
bash ./factory.sh create proba-vps --goal 'Prosta aplikacja demonstracyjna z listą zadań.'
bash ./factory.sh status proba-vps
```

Dopiero po sprawdzeniu celu i kosztów wybierz **Start sprintu** albo wykonaj `bash ./factory.sh start proba-vps`. To uruchamia agentów, kod, weryfikacje i w razie sukcesu lokalną aplikację. Jeżeli ręcznie uruchamiasz długi przebieg przez SSH, użyj `tmux new -s fabryka` (odłącz: `Ctrl+B`, potem `D`; powrót: `tmux attach -t fabryka`) lub zleć operację z panelu. Do diagnostyki:

```bash
bash ./factory.sh status proba-vps
bash ./factory.sh history proba-vps --tail 20
bash ./factory.sh history proba-vps --tokens --tail 20
bash ./factory.sh logs proba-vps --tail 30
bash ./factory.sh stop proba-vps    # tylko gdy chcesz zatrzymać działającą sesję aplikacji
```

### Kopia zapasowa, migracja, aktualizacja

- Zachowuj chronioną kopię `factory/factory.json`, `factory/projects/` (w tym ukryte `.factory/` z historią i plikami danych), `factory/workspaces/` z potrzebnymi próbami oraz prywatnych metadanych `factory/.secrets/`. Nie kopiuje to wolumenów Docker: dla PostgreSQL rób osobny logiczny eksport `pg_dump` lub sprawdzoną kopię spójną z bazą. Kopie mogą zawierać dane klientów i sekrety; przechowuj je szyfrowane poza VPS-em i testuj odtwarzanie.
- Bazy działających aplikacji deklarujących `deployment.postgres` na aktualnej fabryce korzystają z nazwanych wolumenów `sf-pg-data-*`. `stop` ich nie usuwa. Nie wykonuj `docker volume prune -a` ani nie kasuj ręcznie metadanych projektu. Przy migracji z Windows nie kopiuj w ciemno sekretów chronionych DPAPI ani nie przenoś PID-ów jako żywych procesów: Pi i Snyk skonfiguruj na Ubuntu, bazę przenieś logicznym eksportem i zweryfikowanym odtworzeniem. **Stary kontener z bazą tymczasową może stracić dane po zatrzymaniu — zrób eksport przed `stop`.**
- Przed aktualizacją poczekaj na zakończenie zadań fabryki, zrób kopię i zatrzymaj aplikacje przez `factory stop <projekt>`. Zatrzymanie/restart systemd może też zakończyć procesy rozpoczęte z panelu. Wgraj tylko nowe źródła, zachowując dane i lokalną konfigurację. Zbuduj ponownie frontend/API oraz CLI, zaktualizuj `FACTORY_CLI_DLL` w pliku środowiskowym i dopiero wtedy zrestartuj usługę:

  ```bash
  sudo systemctl restart softwarefactory-panel
  curl --fail --silent --show-error http://127.0.0.1:5097/api/health
  ```

  Nie nadpisuj `factory.json` ani danych przez `rsync --delete`. Po aktualizacji modele i aplikacje nie wznawiają pracy samoczynnie. Aktualizuj Ubuntu, Docker, Node, .NET i Pi planowo, z kopią i krótkim testem na wybranej wersji.

### Typowe problemy

| Objaw | Co sprawdzić |
|---|---|
| `Permission denied (publickey)` | Właściwy login/port, klucz w `authorized_keys`, prawa katalogu, odcisk VPS. Użyj konsoli OVH, jeśli nie ma dostępu. |
| `node`, `pi` albo `snyk` not found | Uruchom kontrolę jako `factory`. Sprawdź `command -v`, `HOME` i `PATH` w pliku jednostki. `nvm` ładowany z interaktywnej powłoki nie jest automatycznie widoczny w systemd. |
| Pi zwraca 401 lub brak modelu | Powtórz prywatne logowanie dla konta `factory`, dobierz właściwy model; sprawdź uprawnienia i limit konta u dostawcy. Nie wypisuj tokenów. |
| Docker: brak dostępu do gniazda | `sudo -iu factory id`, `sudo -iu factory docker info`, `sudo systemctl status docker`. Wymagane jest nowe logowanie po przydziale grupy. |
| Panel nie rusza | Sprawdź `FACTORY_ROOT`, istnienie aktualnego CLI DLL, `wwwroot`, `curl` na VPS i `journalctl`. Nie buduj ani nie uruchamiaj panelu jako root. |
| Panel działa na VPS, ale nie lokalnie | Sprawdź, czy tunel nadal działa, na jaki port lokalny przekierowuje, i czy przeglądarka otwiera `127.0.0.1`, nie publiczne IP. |
| Panel działa, ale aplikacja nie | Sprawdź `status`, `logs`, zapisane porty i tunel dla aplikacji. Zajętego portu nie zwalniaj przez zabijanie procesów po nazwie; najpierw zidentyfikuj właściciela. |
| Brak miejsca lub błąd zapisu Docker | `df -h`, `docker system df`, kopia przed czyszczeniem. W panelu można usunąć stare próby po podglądzie, bez kasowania danych aplikacji. |

Dalsze szczegóły: [fabryka](README.md), [panel operacyjny](control-panel/README.md), [Pi Quickstart](https://pi.dev/docs/latest/quickstart), [Docker Engine na Ubuntu](https://docs.docker.com/engine/install/ubuntu/).
