# Obserwowalność Software Factory

Po zalogowaniu do [fabryki](https://factory.softwarestudio.dev/) wybierz **Grafana** w menu. Pulpity otwierają się w osobnej karcie. Sesję sprawdza panel przy każdym żądaniu. Po wylogowaniu odśwież kartę fabryki i zaloguj się ponownie.

## Diagnoza zadania

1. W [Centrum operacyjnym](https://factory.softwarestudio.dev/api/grafana/) sprawdź wiek pomiaru, odsetek błędów i czas P95. Domyślne okno obejmuje ostatnie 24 godziny. P95 to czas, w którym zakończyło się 95% zmierzonych wywołań.
2. Wybierz projekt i przejdź z tabeli problemów do [przebiegów zadań](https://factory.softwarestudio.dev/api/grafana/d/sf-traces/fabryka-przebiegi-zadan). Wybierz sprint, zadanie, rolę lub wynik. Kliknięcie ID zawęża widok do przebiegu lub wywołania. Wyczyść ID, aby zobaczyć również powiązane zdarzenia Self Fix.
3. Porównaj znaczniki czasu, numer próby, etap i wynik z historią w panelu. Widok rozróżnia odmowę recenzenta, blokadę, przerwanie i błąd. Kilka wpisów może opisywać jedno zdarzenie biznesowe. Czasy równoległych operacji mogą się pokrywać.

## Żądania i błędy techniczne

W widoku [HTTP i wyjątki](https://factory.softwarestudio.dev/api/grafana/d/sf-http/fabryka-http-i-wyjatki) wybierz projekt, środowisko i przedział czasu. Panel ma oznaczenie `Factory / portal`. Ruch przez Dev, w tym podgląd QA, ma oznaczenie `dev`. Pulpit pokazuje również `stage` i `prod`. Adresy zewnętrzne obsługiwane przez serwer wejściowy obejmują także zasoby statyczne, Grafanę i automatyczne próby HTTP. Lokalne wywołania z pominięciem serwera wejściowego nie zwiększają liczby żądań.

1. Sprawdź wykres odpowiedzi HTTP i najwolniejsze trasy. Czas obejmuje obsługę żądania na wejściu. Przy długich połączeniach zapis powstaje po zamknięciu.
2. W tabeli błędów kliknij ID śladu albo wklej do filtra wartość nagłówka odpowiedzi `X-Request-Id`. Ten identyfikator trafia jako W3C Trace ID do aplikacji. Serwer generuje własny identyfikator dla każdego zewnętrznego żądania. Klasa HTTP filtruje wyłącznie żądania.
3. Sprawdź obsługę, typ albo rodzinę błędu i widoczną metodę w tabeli wyjątków. Kod HRESULT oznacza przybliżoną klasyfikację, bo różne wyjątki mogą mieć ten sam kod. Sam status 500 nie dowodzi wystąpienia wyjątku. Korelacja wymaga zachowania ID przez proxy i aplikację.

Kolektor co 8 sekund szuka procesów ASP.NET Core panelu i zarządzanych aplikacji na tym samym koncie Linux. Odczytuje zdarzenia diagnostyczne HTTP przez lokalne gniazda EventPipe, maksymalnie z 16 procesów. Widać wyjątki zgłoszone przez hosting i middleware ASP.NET Core. Błędy przechwycone we własnym kodzie, zadania w tle, błędy JavaScript i wyjątki innych platform mogą nie być widoczne. Brak danych sprzed podłączenia, przy wyłączonej diagnostyce, przepełnieniu bufora lub przerwie w działaniu kolektora. Kolektor nie zapisuje komunikatów wyjątków ani pełnych stosów.

Dziennik wejściowy pomija IP, nagłówki, parametry URL i treść. Zapisuje nazwę projektu i ograniczoną listę segmentów tras. Katalog `/var/log/softwarefactory-http` zawiera aktywny plik i do trzech rotacji po 16 MiB. Stare rotacje są usuwane po 48 godzinach przy kolejnej rotacji. Baza przechowuje żądania przez 7 dni i wyjątki przez 30 dni.

## Dane i ograniczenia

- Kolektor działa niezależnie od silnika i panelu. Odczytuje zakończone wiersze z `events.jsonl`, stany projektów i historię Self Fix. Co około 5 sekund sprawdza przyrosty. Zapisuje pozycję pliku oraz dane w jednej transakcji. Po restarcie odczytuje na nowo do 4 MiB poprzednich wpisów i ignoruje duplikaty. Gdy nie odnajdzie początku operacji, nie podaje czasu trwania.
- Wykresy kosztów obejmują dostępne wyceny Pi w zdarzeniach `token.usage` z `accountingVersion=1`. Starsze wpisy bez tej wersji nie są wliczane. Całkowity koszt w portalu może zatem być inny.
- Stan projektów jest próbkowany co minutę, a CPU, pamięć, dysk oraz odpowiedzi HTTP panelu i routera co około 30 sekund. Próby sprawdzają lokalne adresy usług, bez symulacji logowania do poszczególnych aplikacji. Dane VPS są dostępne od chwili instalacji. Brak prób w czasie awarii kolektora oznacza lukę w danych. Pulpit pokazuje wiek ostatniej próbki.
- Osobna baza PostgreSQL przechowuje metadane do 30 dni. Czyszczenie odbywa się co godzinę. Nie kopiuje treści promptów, wiadomości, odpowiedzi agentów, poleceń, ścieżek, surowych komunikatów błędów ani danych logowania. Opis błędu pochodzi z ustalonej listy kategorii i kodów wyjścia.
- Caddy sprawdza sesję za pomocą chronionego endpointu panelu. Do Grafany przekazuje wspólną tożsamość z rolą Viewer przez lokalne gniazdo Unix. Użytkownicy panelu widzą te same dane wszystkich projektów. Rola bazy `sf_viewer` ma odczyt tylko tabel obserwacyjnych. Panel i Grafana nie wymagają wspólnego hasła.

## Utrzymanie na VPS

Katalog instalacyjny to `/opt/softwarefactory/observability`. Polecenia diagnostyczne uruchamiaj w tym katalogu. Nigdy nie publikuj plików `.env` i `ingest` ani pełnego wyniku `docker compose config`.

```sh
systemctl is-active softwarefactory-observer.service
journalctl -u softwarefactory-observer.service -n 10 --no-pager
docker compose ps
dotnet bin/FactoryObserver.dll --test
```

Skrypt `dashboards.py` generuje pliki do katalogu `dashboards`. Po zmianie szablonu wykonaj `python3 dashboards.py dashboards`. Dostawca pulpitów odczytuje zmiany co 30 sekund.

Przy pierwszej instalacji na tym hoście skopiuj pliki tego katalogu do katalogu instalacyjnego należącego do roota. Wymagane są .NET 10, Python 3, OpenSSL, Docker Compose, systemd oraz konta usług factory i caddy. Sprawdź ścieżki i porty w plikach usługi i Compose. Zbuduj kolektor jako zwykły użytkownik, instalując opublikowane pliki w podkatalogu `bin`.

```sh
dotnet publish Collector/FactoryObserver.csproj -c Release -o bin
dotnet bin/FactoryObserver.dll --test
```

Uruchom `bash setup.sh` w katalogu instalacyjnym jako root. Skrypt tworzy hasła przy pierwszej instalacji, uruchamia kontenery i usługę kolektora. SQL inicjuje tylko nowy wolumen. Przy podmianie binariów zrestartuj wyłącznie `softwarefactory-observer.service`. Zachowaj istniejące hasła i wolumeny. Dodaj do witryny fabryki w konfiguracji Caddy dyrektywę `import /opt/softwarefactory/observability/grafana.caddy`, sprawdź konfigurację i przeładuj Caddy. Wbudowany odnośnik w menu wymaga `VITE_FACTORY_GRAFANA=1` podczas budowania frontendu.

Skrypt uruchamia również idempotentną migrację `technical.sql`. Przy aktualizacji istniejącej bazy wykonaj `docker compose exec -T db psql -U postgres -d factory_observations < technical.sql`. Przed pierwszym włączeniem ruchu utwórz katalog przez `install -d -o caddy -g factory -m 2750 /var/log/softwarefactory-http`, zainstaluj aktualną jednostkę systemd i wykonaj `systemctl daemon-reload`. Sprawdź, czy Caddy zapewnia kontu factory odczyt pliku po rotacji.

W tej witrynie uwierzytelnia wyłącznie panel. Caddy 2.6.2 wykorzystuje wolne pole dziennika `user_id` jako nośnik losowego ID żądania. Nie stosuj tej konfiguracji z uwierzytelnianiem Caddy ani z regułami zależnymi od `{http.auth.user.id}`. Po sprawdzeniu tego warunku dodaj do tej samej witryny `import /opt/softwarefactory/observability/traffic.caddy`, sprawdź konfigurację i przeładuj Caddy. Po aktualizacji wersji Caddy sprawdź ponownie filtrację pól.

Aby wyłączyć monitoring, usuń oba importy z witryny, zweryfikuj i przeładuj konfigurację Caddy, a następnie zatrzymaj usługę kolektora i wykonaj `docker compose stop` w katalogu instalacji. Przy kolejnym wydaniu panelu pomiń przełącznik odnośnika.
