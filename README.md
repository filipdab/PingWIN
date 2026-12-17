# PingWIN

Monitor dostępności hostów w czasie rzeczywistym dla Windows – prosta aplikacja WinForms z ciemnym motywem, która cyklicznie pinguje listę adresów i pokazuje ich stan oraz statystyki.

## Funkcje

- Monitorowanie wielu hostów (adres IP lub nazwa hosta) z opcjonalną, edytowalną nazwą
- Status hosta: **online**, **wolny** (czas odpowiedzi > 150 ms), **offline**
- Statystyki: ostatni czas, średnia, min / max, procent utraty pakietów, wysłane / odebrane
- Wykres historii ostatnich 40 prób dla każdego hosta
- Adres MAC i producent karty sieciowej dla hostów z sieci lokalnej (kolumna **MAC**, producent w podpowiedzi)
- Regulowany interwał pingowania i timeout
- Ręczne pingowanie, reset statystyk i kopiowanie adresów zaznaczonych hostów (menu kontekstowe)
- Automatyczny zapis listy hostów w pliku `PingWIN.hosts.txt` obok `PingWIN.exe` – lista przenosi się razem z programem
- **Skanowanie sieci** – sprawdzenie, które adresy w podsieci są zajęte, a które wolne, z eksportem do CSV, TXT i HTML
- Skanowanie **portów TCP** z gotowymi zestawami (WWW, zdalny dostęp, routery MikroTik, IoT, drukarki, bazy danych…)
- Zapamiętywanie ustawień (interwał, timeout, położenie okna) w pliku `PingWIN.settings.ini` obok programu
- Kolumna **NAZWA W DNS** – nazwa z rekordu PTR; gdy ręcznie wpisana nazwa różni się od DNS, kolumna podświetla się na pomarańczowo, a menu kontekstowe ma „Ustaw nazwę z DNS”. Hosty dodane bez nazwy dostają ją z DNS automatycznie
- Menu kontekstowe **Sprawdź porty (SSH, RDP, SNMP)** dla zaznaczonych hostów
- Ciemny pasek tytułu w Windows 10 (20H1+) i Windows 11

## Wymagania

- Windows 10 / 11
- .NET Framework 4.7.2
- Do kompilacji: Visual Studio 2022 lub nowsze (albo MSBuild)

## Kompilacja i uruchomienie

Otwórz `PingWIN.slnx` w Visual Studio i uruchom projekt (F5) albo zbuduj z wiersza poleceń:

```
msbuild PingWIN\PingWIN.csproj /p:Configuration=Release
```

Plik wykonywalny znajdziesz w `PingWIN\bin\Release\PingWIN.exe`.

## Przenoszenie na inny komputer

Lista hostów zapisuje się w pliku `PingWIN.hosts.txt` w tym samym folderze co `PingWIN.exe`. Aby przenieść program razem z listą, skopiuj oba pliki.

- Przy pierwszym uruchomieniu nowej wersji lista zapisana wcześniej w `%APPDATA%\PingWIN\hosts.txt` jest automatycznie przenoszona do nowego pliku.
- Jeśli folderu programu nie da się zapisać (np. `C:\Program Files`), lista nadal jest trzymana w `%APPDATA%\PingWIN\hosts.txt`.

## Obsługa

| Akcja | Sposób |
|---|---|
| Dodanie hosta | Wpisz adres (i opcjonalnie nazwę), kliknij **Dodaj** lub naciśnij Enter |
| Start / stop monitorowania | Przycisk **Start** / **Stop** |
| Zmiana nazwy | Kliknij dwukrotnie komórkę w kolumnie **NAZWA** |
| Usunięcie hosta | Zaznacz i naciśnij Delete lub kliknij **Usuń zaznaczone** |
| Więcej opcji | Prawy przycisk myszy na liście hostów |

## Skanowanie sieci

Skaner jest na drugiej zakładce głównego okna – **Skanowanie sieci** (Ctrl+2; Ctrl+1 wraca do monitora). Monitorowanie hostów działa w tym czasie dalej, a postęp skanowania widać na nazwie zakładki.

Obsługiwane zapisy zakresu (kilka zakresów można rozdzielić przecinkiem):

| Zapis | Znaczenie |
|---|---|
| `192.168.1.0/24` | podsieć w notacji CIDR (bez adresu sieci i rozgłoszeniowego) |
| `192.168.1.10-192.168.1.50` | zakres adresów |
| `192.168.1.10-50` | skrócony zakres w obrębie ostatniego oktetu |
| `192.168.1.*` | odpowiednik `192.168.1.0/24` |
| `192.168.1.5` | pojedynczy adres |

- Adres jest **zajęty**, gdy odpowie na ping (ICMP) albo – w sieci lokalnej – na zapytanie **ARP**. Dzięki ARP wykrywane są też komputery z zaporą blokującą ping; przy okazji odczytywany jest adres MAC.
- Opcjonalnie odczytywana jest nazwa hosta z rekordu PTR w DNS (to samo, co pokazuje `Resolve-DnsName`).
- Z adresu MAC rozpoznawany jest **producent** karty sieciowej (kolumna PRODUCENT, także w eksporcie CSV i HTML). Bazę producentów – plik `manuf` z projektu Wireshark – program pobiera przy pierwszym skanowaniu do `PingWIN.manuf.txt` obok ustawień i odświeża co 60 dni. Adresy losowe (prywatne), których używają telefony i laptopy, są oznaczone na pomarańczowo.
- **Porty TCP** (opcja): dla każdego zajętego adresu sprawdzane są podane porty, np. `22, 80, 443, 8000-8100` (najwyżej 4096). Przycisk **Gotowe zestawy** wstawia typowe listy: podstawowe, WWW, zdalny dostęp, udostępnianie plików, routery (m.in. Winbox i API MikroTika), IoT / przemysł (Modbus, MQTT, RTSP…), drukarki, bazy danych, pierwsze 1024. Wynik trafia do kolumny **OTWARTE PORTY** z nazwą usługi i do eksportów CSV / HTML; filtr **Tylko z otwartymi portami** pokazuje same takie hosty.
- Z opcją „także adresy bez odpowiedzi na ping” porty są sprawdzane na wszystkich adresach – otwarty port albo odrzucone połączenie (RST) też oznacza, że adres jest zajęty (metoda „TCP”). Tak znajdziesz hosty blokujące ping w innych podsieciach, gdzie ARP nie działa.
- Opcja **SNMP (UDP 161/162)** sprawdza na zajętych adresach **SNMP 161/udp** i **SNMP Trap 162/udp**. „SNMP?” oznacza brak odpowiedzi na pusty pakiet UDP – usługa może działać albo zapora go odrzuca (program nie wysyła zapytań SNMP z nazwą społeczności).
- Liczba równoczesnych sprawdzeń, timeout i liczba powtórek są regulowane; skanowanie można anulować.
- Eksport: **CSV** (średnik, UTF-8 z BOM – otwiera się od razu w polskim Excelu), **TXT** (dwa pliki: `…_zajete.txt` i `…_wolne.txt`, jeden adres w linii) oraz **raport HTML**.
- Przycisk **Dodaj zajęte do monitora** (lub menu kontekstowe na zaznaczonych wierszach) przenosi znalezione hosty na główną listę.

## Wersja na macOS

[PingMAC](https://github.com/filipdab/PingMAC) – ten sam monitor i skaner sieci napisany w Swift / SwiftUI.

## Autor

**Filip Dąbrowski** ([filipdab](https://github.com/filipdab)) · [www.dabrowski.in](https://www.dabrowski.in) · [Instagram](https://www.instagram.com/filipdab/)
