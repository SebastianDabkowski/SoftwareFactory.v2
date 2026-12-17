# Ostrzeżenia o oczekiwaniu na model

## Pobieranie kodu

W nagłówku wybranego projektu każdy zalogowany użytkownik może wybrać **Pobierz kod ZIP**. Panel pobiera zaakceptowane pliki z katalogu projektu. Wersje robocze agentów pozostają poza archiwum. Podczas integracji zmian trzeba ponowić pobranie po jej zakończeniu.

Trasa `GET /api/projects/{name}/source.zip` ma tę samą obsługę w panelu i czytniku przejściowym. W drugim przypadku sesję sprawdza Caddy za pośrednictwem panelu. Przed usunięciem importu sprawdź, czy główny panel obsługuje już obie funkcje. Bez logowania pobranie musi zwracać 401.

## Skille agentów podczas aktualizacji panelu

Przed włączeniem usługi utwórz katalog `/opt/softwarefactory/SoftwareFactory.v2/factory/.agent-skills` z właścicielem `factory:factory` i trybem `0700`. Usługa może zapisywać tylko w tym katalogu fabryki. Główny panel musi autoryzować `GET /api/admin/agent-models` wyłącznie dla administratorów.

Caddy sprawdza sesję administratora na tej trasie przed przekazaniem zapytań do `/api/admin/agent-skills` i operacji zapisu. Znacznik administratora ustawia wyłącznie proxy po potwierdzeniu sesji. Zachowaj ograniczenie dostępu do gniazda, usuwanie nagłówka na innych trasach i wymóg `X-Factory-Request: 1` przy zapisie JSON. Przed wyłączeniem usługi pomocniczej sprawdź odczyt i zapis biblioteki w głównym API.

## Aktywność agentów

Czytnik obsługuje również `GET /api/evals` z tymi samymi filtrami co panel. Caddy weryfikuje sesję przez główny panel przed przekazaniem zapytania do gniazda. Przed usunięciem importu potwierdź dostępność ocen w głównym API i odpowiedź 401 dla użytkownika bez sesji.

Nowy panel zwraca `agentActivity` w chronionej odpowiedzi `GET /api/overview`. Przy standardowym uruchomieniu nie trzeba dodawać usług ani tras. Dane pochodzą z ostatnich 4 MiB dziennika każdego zajętego projektu. Bardzo duże równoległe przebiegi mogą wypchnąć starsze informacje poza to okno. Odczyt nie zmienia stanu projektu i nie wywołuje agentów.

Terminy ponowienia po wyczerpaniu limitu i po HTTP 429 pochodzą z dziennika. Odliczanie jest odświeżane przy kolejnym odczycie panelu. Upływ terminu nie potwierdza rozpoczęcia pracy. Po pięciu minutach bez zdarzeń i bez otwartego wywołania panel sygnalizuje brak aktywności, jeśli polecenie lub sprint nadal trwa. Przyczyną może być też operacja techniczna.

## Wdrożenie interfejsu bez zatrzymywania starszego panelu

Usługa `softwarefactory-panel` uruchamia procesy CLI we własnej grupie. Przy aktywnych sprintach pozostaw ją uruchomioną. Poniższe pliki służą wyłącznie do okresu przejściowego.

1. Opublikuj `control-panel/ActivityHost/FactoryControl.ActivityHost.csproj` do oddzielnego katalogu `/opt/softwarefactory/agent-activity`. Zainstaluj pliki `softwarefactory-activity.socket` i `softwarefactory-activity.service` w `/etc/systemd/system`, wykonaj `systemctl daemon-reload` i `systemctl enable --now softwarefactory-activity.socket`. Gniazdo jest przeznaczone tylko dla Caddy.
2. Dodaj do witryny panelu import `agent-activity.caddy`. Sprawdź konfigurację i przeładuj Caddy. Trasa ma wymagać zalogowania do panelu. Bez sesji żądanie `GET /api/agent-activity` powinno zwrócić 401. Nie udostępniaj czytnika na porcie publicznym.
3. Zbuduj frontend z `VITE_ACTIVITY_BRIDGE=1`, zachowując istniejące ustawienie Grafany. Zastąp plik wejściowy dopiero po instalacji zasobów. Interfejs pobiera pomocniczą odpowiedź tylko wtedy, gdy główny panel nie zwraca jeszcze `agentActivity`.
4. Gdy pełna aktualizacja panelu jest bezpieczna, opublikuj go z nowym API. Po potwierdzeniu obecności `agentActivity` w przeglądzie usuń dodatkowy import, zweryfikuj i przeładuj Caddy. Wykonaj `systemctl disable --now softwarefactory-activity.socket` i zatrzymaj `softwarefactory-activity.service`. Pomiń `VITE_ACTIVITY_BRIDGE` w kolejnych kompilacjach.
