# MatBu

MatBu (Matthix + Backup) sichert Ordner, SMB-Freigaben, Docker-Volumes und Proxmox-Gäste, auch von einem Standort zum anderen: Eine Primary steuert alles, eine Secondary im entfernten Netz verbindet sich ausgehend über HTTPS mit ihr.

**Deduplizierende Backups** (die empfohlene Methode) legen alles in einen gemeinsamen Blockspeicher am Ziel. Jede Version ist vollständig, übertragen und gespeichert werden nur Blöcke, die das Ziel noch nicht hat, und nichts davon wird im Cache gesammelt. Proxmox VE kann direkt hineinsichern, als wäre MatBu ein Proxmox Backup Server. Mehr dazu unter [Deduplizierende Backups](#deduplizierende-backups) und [Proxmox VE sichern](#proxmox-ve-sichern).

**Macs** sichern mit Time Machine zu MatBu, jeder mit eigenem Passwort und eigener Platzgrenze: [Time Machine](#time-machine).

Full-Archive erhalten eine SHA-256-Prüfsumme, die im Job gespeichert und bei Gateway-Transfers, lokalen Zielkopien sowie vor einem Restore erneut geprüft wird. Beschädigte oder unvollständige Transfers werden verworfen und über den vorhandenen Checkpoint-/Retry-Pfad neu übertragen. „Fertig“ heißt: Die Datei wurde am Ziel zurückgelesen und hat Größe und Prüfsumme der Quelle.

## Screenshots

Alle Bilder zeigen eine Demo-Installation mit erfundenen Quellen, Zielen und Jobs: eine Primary, eine Secondary „Filiale Nord“ und ein NAS. Die Oberfläche ist aus MatUi gebaut, dem Toolkit von MatDesign.

![Dashboard mit laufender Übertragung, Aktivität der letzten 7 Tage, Systemstatus und letzten Ausführungen](docs/images/dashboard.png)

*Dashboard: Kennzahlen (laufend, Backups und Fehler der letzten 24 Stunden, erreichbare Objects), aktive Ausführungen mit Live-Geschwindigkeit, Ausführungsaktivität der letzten 7 Tage, Systemstatus der Instanzen und Objects mit Warnung sowie letzte Ausführungen und Jobs mit Datei-Explorer.*

![Job-Liste mit Tags, Backup-Weg, Zustand und nächstem Lauf](docs/images/jobs.png)

*Jobs: Methode, Tags und Zeitplan je Job, Backup-Weg Quelle → Ziel über die Instanzen, gesicherte Version, nächster Lauf und belegter Speicher; darüber Suche, Filter und Sortierung. Je Zeile: sofort starten, Datei-Explorer, bearbeiten (gelöscht wird auf der Bearbeitungsseite).*

![Historie mit laufender Ausführung und abgeschlossenen Backups](docs/images/jobs-list.png)

*Historie: jede Ausführung mit Weg und tatsächlichem Ziel, Live-Fortschritt, Geschwindigkeit und Phase, Datenmenge und Effizienz (wiederverwendete Daten bei inkrementellen Verfahren); filterbar nach Zustand und Tag, laufende Ausführungen lassen sich hier abbrechen, fehlgeschlagene erneut starten.*

![Detailseite einer laufenden Ausführung mit Echtzeit-Fortschritt](docs/images/job-detail.png)

*Detailseite einer laufenden Ausführung: Gesamtfortschritt mit Ø-Geschwindigkeit und Restzeit, die drei Pipeline-Stufen (Lesen und Komprimieren, Überträgt, Schreibt Ziel), Weg und Ziel, Kennzahlen und „Ausführung abbrechen“; das Ablaufprotokoll hat einen eigenen Tab.*

![Datei-Explorer einer Backup-Version mit Auswahl für den Restore](docs/images/restore.png)

*Datei-Explorer und Restore: die Backupversionen eines Jobs, Details der gewählten Version, Ordner und Dateien durchsuchen, auswählen und herunterladen; ausgewählte Dateien und Ordner werden in einen neuen Unterordner eines Ziel-Objects wiederhergestellt.*

![Formular „Job bearbeiten“ mit dem Tab Datenweg](docs/images/job-edit.png)

*Job bearbeiten in fünf Tabs: Allgemein (Name, Tags), Datenweg (Quelle, Ziel, Ordnerauswahl, hier zu sehen), Verfahren (Backup-Methode, Kompression, Anwendungskonsistenz), Zeitplan (Intervall, täglich, Wochentage) sowie Aufbewahrung und Wiederholung. Darunter Speichern und Zurück, rechts Löschen.*

![Objects mit Speicherort, Instanz und Testergebnis](docs/images/objects.png)

*Objects: Quellen und Ziele mit Typ, Richtung, Adresse, zuständiger Instanz, Zustand und Zeitpunkt des letzten Erreichbarkeitstests.*

<img src="docs/images/mobile.png" width="320" alt="Historie auf dem Handy: Ausführungen als Karten mit Status, Fortschritt und Zeitpunkt" />

*Auf dem Handy: Tabellen werden zu Karten, das Menü liegt hinter dem Menü-Symbol. MatBu lässt sich als App installieren (PWA).*

## Starten

Ein Container übernimmt Oberfläche, Scheduler, Benachrichtigungen und die Ausführung der Jobs. Für jeden Branch gibt es einen Stack, ohne Umgebungsvariablen und ohne Platzhalter:

| Stack | Datei | Image | Version |
|---|---|---|---|
| Release (`main`) | `docker-compose.yml` | `ghcr.io/real-ttx/matbu:latest` | `<major>.<minor>.<Build>-<Datum>`, z. B. `0.7.42-20261109` |
| Development (`dev`) | `docker-compose.dev.yml` | `ghcr.io/real-ttx/matbu:nightly` | `nightly-<Build>-<Datum>` |
| Lokal | `docker-compose.local.yml` | aus diesem Ordner gebaut | `local-<Datum>` |

```bash
docker compose up -d                                        # Release
docker compose -f docker-compose.dev.yml up -d              # Development
docker compose -f docker-compose.local.yml up -d --build    # Lokal: jede Änderung neu bauen und starten
```

Die Oberfläche ist danach unter `http://localhost:9293` erreichbar (erste Anmeldung `admin` / `admin`, danach das Passwort ändern). Der lokale Stack und `dotnet run` (Development) haben zusätzlich das Testkonto jeder Mat-App, `admin@example.com` / `Start12345` (Administrator); Release- und Nightly-Images legen es nie an. Alle Daten liegen im Volume `web-data` des Stacks (`matbu_web-data`, `matbu-dev_web-data`, `matbu-local_web-data`). Zeitzone, Transfer, Benachrichtigungen und Secondary-Instanzen werden in der Oberfläche eingestellt. Die Version steht unten links im Menü; ein Klick darauf öffnet **Über MatBu**.

Laufen zwei MatBu-Container auf demselben Datenvolume (z. B. Web und Worker einer getrennten Installation wie in Mattiverse), führt immer nur einer die Jobs aus: Er hält die Sperre `/data/executor.lock`, der andere übernimmt erst, wenn der erste stoppt. `MATBU_ALL_IN_ONE` wird dafür nicht mehr gebraucht.

Für Zugriffe aus anderen Netzen gehört vor Port 9293 ein HTTPS-Reverse-Proxy; die Secondary baut ihre Verbindung ausgehend zu dessen öffentlicher HTTPS-Adresse auf. `MATBU_TRUST_FORWARD_HEADERS=true` darf nur in diesem abgeschirmten Proxy-Aufbau gesetzt werden.

### Umstieg von `docker-compose.production.yml`

Bis Version 0.6 hieß der Dienst `matbu` und das Volume `matbu_matbu-data`. Der Release-Stack nennt sie jetzt `web` und `matbu_web-data`. Die Daten einmalig umziehen, bevor der neue Stack startet:

```bash
docker compose -p matbu down                     # alten Container stoppen (das Volume bleibt)
docker volume create matbu_web-data
docker run --rm -v matbu_matbu-data:/from -v matbu_web-data:/to alpine sh -c "cp -a /from/. /to/"
docker compose up -d --remove-orphans
```

Das alte Volume `matbu_matbu-data` erst löschen, wenn die Jobs und Versionen im neuen Stack zu sehen sind.

## Production-Secondary in einem entfernten Netzwerk

Auf der Primary unter **Instanzen → Secondary erstellen** nur Name und die von außen erreichbare Primary-Adresse eintragen. MatBu erzeugt das Instance-Token automatisch, speichert es verschlüsselt und zeigt anschließend ein vollständig ausgefülltes Production-Compose an. Dieses über **Compose herunterladen** als `docker-compose.yml` auf den entfernten Host übertragen und dort starten:

```bash
docker compose up -d
```

Das Compose lädt dasselbe Image wie die Primary (`:latest`, bei einer Nightly-Primary `:nightly`), damit beide dasselbe Protokoll sprechen. Alle Werte (Primary-Adresse, Instance-Token) sind eingetragen; Quellcode, lokaler Build, `.env`-Datei und manuell erzeugte Tokens sind nicht erforderlich. Das Token kann in der Primary auf der Setup-Seite bewusst erneuert werden; das bisherige Compose wird dadurch sofort ungültig. Die drei Variablen `MATBU_INSTANCE_ROLE`, `MATBU_PRIMARY_ENDPOINT` und `MATBU_INSTANCE_TOKEN` sind die Identität der Secondary und deshalb die einzigen Umgebungsvariablen eines MatBu-Compose.

Der GitHub-Workflow `.github/workflows/build.yml` testet jeden Push und jeden Pull Request und veröffentlicht vom Branch `main` die Release-Version mit `:latest`, vom Branch `dev` die Nightly-Version mit `:nightly` (jeweils auch unter der Versionsnummer als Tag). Das GHCR-Package muss nach dem ersten Lauf einmalig öffentlich geschaltet werden, damit entfernte Hosts es ohne `docker login` laden können.

Die Secondary veröffentlicht keinen Port und benötigt keine eingehende Firewall-Regel. Zwei Ausnahmen gibt es, beide nur in ihrem eigenen Netz: Port 8007, wenn Proxmox direkt in ein Ziel dieser Secondary sichert (siehe [Proxmox VE sichern](#proxmox-ve-sichern)), und Port 445 oder der dort eingestellte, wenn Macs hierher sichern (siehe [Time Machine](#time-machine)). Zur Primary verbindet sie sich ausschließlich ausgehend zu `MATBU_PRIMARY_ENDPOINT`; bei HTTPS normalerweise über TCP 443. Das Docker-Socket-Mount ist nur nötig, wenn Docker-Volumes dieses entfernten Hosts gesichert werden sollen. Den Verbindungsstatus sieht man auf der Primary unter **Instanzen** oder auf dem Remote-Host mit:

```bash
docker compose logs -f secondary
```

Dort steht „Connected to the Primary“, sobald die Verbindung steht. Einzelne Anfragen schreibt MatBu nicht mit; für die Fehlersuche schaltet sie die Umgebungsvariable `Logging__LogLevel__System.Net.Http.HttpClient=Information` ein, auf der Primary `Logging__LogLevel__Microsoft.AspNetCore=Information`.

Der Healthcheck des Images prüft `/api/health`. SQLite, Sitzungen, verschlüsselte Zugangsdaten und Data-Protection-Schlüssel liegen gemeinsam im Datenvolume des Stacks. Dieses Volume muss selbst regelmäßig gesichert werden und darf nicht auf einem NFS-/SMB-Dateisystem betrieben werden. Vor einer Wiederherstellung des MatBu-Systemvolumes müssen alle MatBu-Container des Stacks gestoppt sein.

Der Docker-Socket gewährt dem Container praktisch administrative Kontrolle über den Docker-Host; `:ro` begrenzt die Docker-API nicht. Der Mount ist für Docker-Volume-Backups und Container-Konsistenzsteuerung vorgesehen. MatBu deshalb nur auf einem dedizierten, vertrauenswürdigen Backup-Host betreiben und den Socket nicht an fremde Container weitergeben.

### Bandbreite begrenzen

Damit ein Backup die Internetleitung eines Standorts nicht füllt, lässt sich unter **Instanzen → Secondary bearbeiten → Bandbreite begrenzen** für jede Richtung eine Grenze in Mbit/s eintragen. Leer heißt unbegrenzt.

- **Wann:** Mit **Von** und **Bis** gilt sie nur in dieser Zeit, auch über Mitternacht (Zeitzone aus **Einstellungen → Allgemein**). Ohne **Auch am Wochenende** gilt sie nur von Montag bis Freitag; eine Nacht zählt zu dem Tag, an dem sie beginnt.
- **Wofür:** Alle Daten zwischen der Primary und diesem Standort teilen sich die Grenze, auch mehrere Jobs gleichzeitig. Steuerung und Fortschritt gehen immer sofort durch. Sichert Proxmox in ein Ziel des Standorts, gehen die Daten direkt dorthin und zählen nicht dazu.
- **Änderungen** gelten nach wenigen Sekunden, auch für einen laufenden Job. Dessen Seite nennt die Grenze neben der Geschwindigkeit.
- **Vom Standort hierher** sendet die Secondary selbst gleichmäßig, damit auf der Leitung dort Platz für anderes bleibt. Eine ältere (bis 0.7.48) sendet noch in Stößen, und die Grenze gilt nur im Durchschnitt: Bitte MatBu dort aktualisieren.
- **Reverse-Proxy:** Beendet er Anfragen nach 60 Sekunden (bei Traefik `readTimeout`), gehen große Blöcke bei wenigen Mbit/s schneller durch als erlaubt, bei der inkrementellen Methode auch zweimal. Bitte die Zeitgrenze im Proxy erhöhen.

## Aktueller Stand

- Dashboard mit Aktivitätsübersicht und Systemstatus
- getrennte Bereiche für Tasks, Objects und Benutzer
- Oberfläche aus MatUi (MatDesign): Menü, Toolbar mit Suche, Filter und Sortierung über jeder Liste, Tabellen, die auf dem Handy zu Karten werden, Dialoge, Hell/Dunkel/System
- SQLite-Persistenz im Volume (`/data/matbu.db`) mit Tabellen für Objects, Tasks, Users und Sessions
- ASP.NET-Core-API für Summary, Tasks, Objects, Benutzer und Login-Startpunkt
- lokale Anmeldung mit PBKDF2-Passwort-Hashing und 12-Stunden-Session-Cookie im persistenten Store
- Hintergrund-Scheduler für aktivierte Tasks mit Intervallen bis zur Transfer-Engine
- Object-Typ `DockerVolume` als vorbereitete Backup-Quelle
- isolierter Docker-Volume-Worker mit read-only Socket-Mount und TAR-Archivierung
- SMB-Zielablage über einen im Worker gemounteten Share-Pfad mit Erreichbarkeitsprüfung
- Lesen und Schreiben auf SMB-Freigaben über SMBLibrary: jede Datei als `.partial`, nach dem Zurücklesen und SHA-256-Vergleich umbenannt; bricht die Verbindung ab, geht es am Stand der Freigabe weiter (`smbclient` dient nur noch dem Verbindungstest, der Ordnerauswahl und dem Archivieren von SMB-Quellen)
- Dockerfile und Dev-/Release-Compose auf Port 9293
- serverseitige Razor Pages für Dashboard, Jobs, Historie, Objects, Instanzen, Protokoll, Benutzer und Einstellungen
- Akzentfarbe `#0b7f8a` aus der MatDesign-Registry
- alle Zeiten in der Zeitzone aus **Einstellungen → Allgemein**, auch im Container (der selbst auf UTC läuft) und in den Live-Ansichten
- Monitoring-Health-Endpunkt mit persistentem Admin-Token
- deduplizierende Backups in einen gemeinsamen Blockspeicher (Repository) mit zweiter Kopie, laufender Prüfung und eigener Seite je Ziel
- Empfang von Proxmox VE wie ein Proxmox Backup Server: laufende VMs schicken nur geänderte Blöcke
- Computer von Personen: im Browser verbinden, jede Person sieht nur ihre eigenen Dateien, Speicherplatz je Person (mit [MatBu Desktop](https://github.com/Real-TTX/MatBuDesktop) für Windows und Mac)
- Time-Machine-Server für Macs mit eigener Platzgrenze je Zugang, auf der Primary und an jeder Secondary
- Ziele, deren Sicherungen nur mit einem Schlüssel lesbar sind, auch an einer Secondary
- Kommandozeile zum Auflisten, Prüfen und Wiederherstellen ohne MatBu-Server
- Full, Forward Incremental, Differential und Reverse Incremental mit SHA-256-Chunk-Katalogen
- Proxmox VE als Quelle mit API-Token, VM-/CT-Auswahl und `vzdump`-Snapshots
- Echtzeit-Job-Fortschritt: Gesamtbalken mit %, Ø-Speed und ETA sowie die Stufen des Laufs (gelesen, übertragen oder verglichen, geschrieben) mit momentaner Geschwindigkeit – in Liste, Dashboard und Detailseite (1-2s-Polling)
- Transfer-Backpressure und Sparse-Cache begrenzen den Cache-Bedarf der Secondary auf den un-übertragenen Rückstand
- Free-Space-Guard auf den Primary-Empfangspfaden bricht kontrolliert ab, bevor der Cache-Datenträger vollläuft
- Direkt-ins-Ziel-Streaming für LocalFolder- und SMB-Ziele: kein vollständiges Cache-Duplikat auf der Primary (SMB offset-adressiert via SMBLibrary), Integrität via Zurücklesen + SHA-256
- Grazile Job-Abbrüche: laufende und wartende Ausführungen können abgebrochen werden (Zustand „Abgebrochen", kein Retry, Cleanup, Secondary-Abbruchsignal)
- parallele Quellgrößen-Ermittlung, damit %/ETA verfügbar sind, ohne den Transferstart zu blockieren
- installierbar als PWA (Manifest, Service Worker, iOS-/Android-Icons, Safe Areas); ohne Verbindung zeigt MatBu eine Offline-Seite bzw. ein Banner und lädt die Ansicht nach der Wiederverbindung neu, damit keine veralteten Backup-Zustände stehen bleiben
- **Über MatBu** (Klick auf die Version unten links im Menü oder im Benutzermenü): Version, Kanal, Build-Datum, Rolle; `robots.txt` (nichts indexieren) und `llms.txt`

## Aufbau

- `Pages/` – Razor Pages; sie lesen und ändern nichts selbst, sondern rufen den Business-Layer auf.
- `Logic/` – der Business-Layer als statische Klassen (`BackupObjectLogic`, `UserLogic`, …) mit dem Kontext `Biz` (Store, angemeldeter Benutzer, Dienste). Jede Methode prüft die Berechtigung selbst (`RequireEditor`, `RequireAdmin`); Seiten und API teilen sich dieselben Regeln. Rollen: Administrator (alles), Operator (Jobs, Objects, Instanzen, Tags), Benutzer (nur lesen).
- `Api/` – die Minimal-APIs (eigene API, Gateway zwischen Primary und Secondary, Monitoring).
- Die Oberfläche ist aus **MatUi** gebaut, dem Toolkit von MatDesign (eine Kopie unter `wwwroot/matui`; `scripts/update-matui.ps1` holt eine neuere aus MatDesign): Menü, Kopfzeile, Dialoge, Formulare, Tabellen, Icons, Hell/Dunkel. Was nur MatBu braucht, steht in `wwwroot/css/matbu.css` und `wwwroot/js/matbu.js`. Der Look ist `airy` (`data-look="airy"` auf `<html>` in jedem Layout, MatDesign-Regel COLOR-12).
- `Controls/` und `Pages/Shared/_Toolbar`, `_Pager`, `_ActionBar`, `_Tabs`, `_Flash`, `_FormErrors` – die gemeinsamen UI-Bausteine mit Codebasis (Toolbar mit Suche, Filter- und Sortier-Dialog über jeder Liste, Seitenwahl direkt darunter, Aktionen links unten von positiv nach negativ, Formular-Buttons Speichern · Zurück · Löschen, Tabs, Meldungen).
- `Services/` – die Backup- und Transfer-Engine, `Data/` – SQLite (jede Tabelle mit `CreateDate`, `CreateUserId`, `UpdateDate`, `UpdateUserId`).
- Logo in Detailstufen unter `wwwroot/img/logo/` (Mark, Logo hell/dunkel, Mono) sowie `wwwroot/favicon.svg` und `wwwroot/img/icon-maskable.svg`; die PNG-Icons rendert `tools/icons.js`.

## Deduplizierende Backups

Backup-Methode **Deduplizierend (empfohlen)** im Job. Quelle kann ein Ordner, eine SMB-Freigabe, ein Docker-Volume oder Proxmox sein, Ziel ein Ordner oder eine SMB-Freigabe, jeweils an der Primary oder an einer Secondary.

- **Ein Speicher je Ziel:** Alle Jobs eines Ziels teilen sich das Repository unter `MatBu/repository/`. Gleicher Inhalt liegt dort einmal, egal aus welcher Datei, Version, VM oder von welchem Standort er kommt. Umbenannte und verschobene Dateien werden nicht noch einmal übertragen; bei einer geänderten Datei nur die geänderten Stellen.
- **Jede Version ist vollständig.** Es gibt keine Kette aus Voll- und Teilsicherungen; jede Version lässt sich einzeln löschen.
- **Kein Zwischenspeichern:** Gelesen, verglichen, gepackt und übertragen wird im Strom. Weder die Primary noch die Secondary braucht Platz für eine Kopie der Quelle.
- **Wenig Arbeitsspeicher:** MatBu richtet sich nach dem, was der Container bekommt. 256 MB je Container genügen, auch mit verschlüsseltem Ziel: Testläufe mit 2,5 GB, darunter 15.000 kleine Dateien, liefen damit fehlerfrei durch. 192 MB reichen, wenn Quelle und Ziel an verschiedenen MatBu liegen; liegen beide am selben, kann das System MatBu beenden, und der Job beginnt von selbst noch einmal. Jobs, die gleichzeitig in mehrere Ziele am selben MatBu schreiben, brauchen dort 512 MB. Reicht der Speicher nicht, versucht es der Job später von selbst noch einmal. Ohne Grenze belegten Primary und Secondary mit einem Job je höchstens rund 500 MB.
- **Unterbrechungen:** Ist die Leitung weg, wartet ein Lauf bis zu 30 Minuten und macht dann an derselben Stelle weiter; dauert es länger, wartet der Job (siehe [Unterbrechungen](#unterbrechungen)). Blöcke, die schon am Ziel liegen, gehen kein zweites Mal über die Leitung. Eine Version erscheint erst, wenn alle ihre Blöcke geschrieben und zurückgelesen sind.
- **Langsame Leitungen:** Unterwegs ist immer nur, was in etwa einer Minute ankommt, mindestens aber ein Block (bis 4 MB). Ein Reverse-Proxy, der Anfragen nach 60 Sekunden abbricht (bei Traefik `readTimeout`), braucht unter 1 Mbit/s eine höhere Grenze. Eine Wiederherstellung fragt bis zu vier Antworten im Voraus an und holt viele kleine Dateien gemeinsam.
- **Dateien, die sich nicht lesen lassen,** brechen den Lauf nicht ab. Er endet mit Hinweisen, und der letzte lesbare Stand der Datei bleibt erhalten. Nur wenn eine SMB-Freigabe für 20 Dateien hintereinander nicht antwortet, hält MatBu sie für ausgefallen und beendet den Lauf ohne neue Version.
- **Verschwindet ein großer Teil der Quelle,** etwa weil eine Festplatte nicht eingehängt ist oder Schadsoftware Dateien verschlüsselt und umbenannt hat, hält MatBu die alten Versionen fest, bis jemand das auf der Seite des Repositorys bestätigt. Dateien, die nur umbenannt oder verschoben wurden, zählen dabei nicht als verschwunden.

Das Verfahren ersetzt die älteren Methoden für neue Jobs. Bestehende Jobs und ihre Versionen bleiben unverändert und wiederherstellbar; ein Job, der umgestellt wird, beginnt im Repository mit einer ersten vollständigen Übertragung.

### Seite „Repository“

**Objects → Ziel → Repository** zeigt Belegung, Versionen je Job und Gast, Schäden und den Stand der zweiten Kopie. Einmal am Tag wendet MatBu die Aufbewahrung an, räumt auf und liest einen Teil der Blöcke zur Kontrolle neu, sodass nach etwa 30 Tagen alles einmal geprüft ist. **Jetzt prüfen** und **Speicher freigeben** erledigen das sofort.

Gelöschtes gibt Platz verzögert frei: Blöcke ohne Version bleiben 14 Tage und danach mindestens 3 Tage im Papierkorb des Repositorys, damit ein Versehen nicht endgültig ist. **Speicher freigeben** wartet das nicht ab. Ist von einer Version das Inhaltsverzeichnis nicht lesbar, gibt MatBu nichts frei, bis es wieder lesbar ist oder **Unlesbare Versionen verwerfen** sie gelöscht hat.

Eine Secondary, an der nur die Quelle liegt, kann Versionen ihres Jobs hinzufügen, aber keine löschen und keine anderer Jobs lesen. Wer diesen Rechner übernimmt, kann vorhandene Backups also nicht vernichten.

### Zweite Kopie

Im Job unter **Aufbewahrung** lässt sich ein **zweites Ziel** wählen. Jede Version kommt nach dem Lauf auch dorthin, mit eigener Aufbewahrung und ohne die Quelle noch einmal zu lesen. Übertragen wird nur, was dort fehlt. Schlägt das über Stunden fehl, meldet MatBu es wie einen fehlgeschlagenen Lauf.

Schutz und Notiz einer Version kommen bei jedem Kopieren mit, auch nachträglich. Aufgehoben wird der Schutz an jedem der beiden Ziele für sich: Was am zweiten Ziel gesetzt ist, ändert MatBu dort nicht.

### Ohne MatBu-Server

Das Repository enthält alles, was zum Wiederherstellen nötig ist; die Datenbank von MatBu ist dafür nicht erforderlich. Nach einem Serverausfall das Ziel in einem neuen MatBu als Object anlegen und auf der Seite **Repository** übernehmen, dann erscheinen die Versionen wieder. Oder direkt auf der Kommandozeile, mit nur lesend eingebundenem Ziel:

```bash
docker run --rm -v /mnt/nas/backup:/ziel:ro ghcr.io/real-ttx/matbu repository ls /ziel
docker run --rm -v /mnt/nas/backup:/ziel:ro ghcr.io/real-ttx/matbu repository verify /ziel
docker run --rm -v /mnt/nas/backup:/ziel:ro -v /mnt/neu:/ausgabe ghcr.io/real-ttx/matbu \
  repository restore /ziel --version <Kennung> --to /ausgabe
```

Der Aufbau der Dateien steht in [docs/REPOSITORY-FORMAT.md](docs/REPOSITORY-FORMAT.md).

### Verschlüsseln

Ohne Verschlüsselung kann jeder, der an das Ziel kommt, die Daten lesen. Für ein Ziel außer Haus oder auf einem fremden NAS deshalb unter **Objects → Ziel** die Option **Sicherungen verschlüsseln** einschalten. Dann sind dort weder Dateinamen noch Inhalte lesbar.

1. Die Option vor der ersten Sicherung einschalten. Liegt dort schon etwas oder läuft gerade eine Sicherung dorthin, lässt sie sich nicht mehr ändern.
2. Nach dem Speichern zeigt MatBu den **Wiederherstellungsschlüssel**. Kopieren oder als Textdatei herunterladen, getrennt vom Ziel aufbewahren und **Ich habe den Schlüssel aufbewahrt** bestätigen. Vorher schreibt kein Job dorthin.

**Ohne Schlüssel sind die Sicherungen verloren.** Solange der Server läuft, zeigt er ihn Administratoren auf der Seite **Repository** noch einmal. Nach einem Serverausfall fragt ein neues MatBu dort danach.

- Vorhandene Sicherungen verschlüsseln: ein neues, verschlüsseltes Ziel anlegen und es im Job als **zweites Ziel** wählen. MatBu kopiert die Versionen dorthin, ohne die Quelle noch einmal zu lesen. Das erste Ziel bleibt, wie es ist.
- Der Schlüssel gehört zum Ordner: Ein zweites Object für denselben Ordner nimmt denselben Schlüssel. Einen bestätigten Schlüssel behält MatBu, auch wenn das Ziel gelöscht wird, und nimmt ihn von selbst wieder, sobald der Ordner wieder eingetragen ist.
- Fehlt der Schlüssel, schreibt MatBu nichts an dieses Ziel. Ist er verloren, den Ordner am Ziel löschen und auf der Seite **Repository** **Neu anfangen** wählen; das Ziel bekommt dann einen neuen.
- Ein verschlüsseltes Ziel nimmt nur die Methode **Deduplizierend**, Proxmox VE direkt in MatBu und Computer von Personen. Ältere Methoden und Time Machine lehnt MatBu dort ab, ebenso ein Restore in diesen Ordner.
- Eine Secondary am Ziel bekommt den Schlüssel bei jeder Aufgabe und behält ihn nur im Arbeitsspeicher. Startet sie neu, während die Primary nicht erreichbar ist, warten direkte Sicherungen von Proxmox, bis die Primary wieder da ist. Eine Secondary mit einer älteren Version lehnt MatBu für ein solches Ziel ab.
- Zu sehen bleiben am Ziel Zahl, Größe und Zeit der Dateien. Was genau verschlüsselt ist und wie, steht in [docs/REPOSITORY-FORMAT.md](docs/REPOSITORY-FORMAT.md#verschlüsselt).
- In der eigenen API heißt die Option `isEncrypted` (`/api/objects`). Den Schlüssel gibt die API nicht heraus.

Auf der Kommandozeile kommt der Schlüssel aus einer Datei (`--key-file`) oder aus der Variable `MATBU_REPOSITORY_KEY`:

```bash
docker run --rm -v /mnt/nas/backup:/ziel:ro -v ./schluessel.txt:/schluessel.txt:ro ghcr.io/real-ttx/matbu \
  repository ls /ziel --key-file /schluessel.txt
```

### Bekannte Grenzen

- Ein Repository gehört genau einem MatBu. Zwei Installationen dürfen nicht in dasselbe Ziel schreiben; das zweite wird abgewiesen.
- Bei Docker-Volumes werden erweiterte Attribute (ACLs) nicht gesichert.
- Solange eine Version dauerhaft beschädigt ist, werden angebrochene Blockdateien nicht zusammengefasst. Ganz ungenutzte gibt MatBu trotzdem frei.
- Ein Ziel, das schon Backups älterer Methoden enthält, behält sie daneben; zwischen beiden wird nicht dedupliziert.

## So ist MatBu aufgebaut

**Object → Job → Lauf**, für alles gleich. Ein Object ist etwas, das gesichert wird oder Sicherungen aufnimmt: ein Ordner, eine SMB-Freigabe, ein Docker-Volume, ein Proxmox, ein Mac, ein Computer. Ein Job sagt, welches Object wohin gesichert wird und wie lange die Versionen bleiben. Jede Sicherung steht als Lauf in der Liste.

Im Job steht auch, **wer startet**:

| Wer startet | Quellen | Im Job |
|---|---|---|
| MatBu | Ordner, SMB, Docker-Volume, Proxmox | Zeitplan und Auswahl |
| Die Quelle selbst | Proxmox, Macs, Computer von Personen | Warnung, wenn nichts mehr ankommt |

Startet die Quelle, kann MatBu nichts anstoßen, aber merken, wenn sie ausbleibt: Kommt länger als die eingestellten Tage nichts an, meldet MatBu das einmal wie einen fehlgeschlagenen Lauf, auch über die [Benachrichtigungen](#benachrichtigungen). Vorgegeben sind 2 Tage bei Proxmox und 7 bei Macs und Computern; 0 schaltet die Warnung ab. Sie endet, sobald wieder etwas ankommt.

**Beim Update** werden vorhandene Zugänge für Proxmox und Time Machine zu Objects und Jobs. Namen, Token, Passwörter und Versionen bleiben, in Proxmox und an den Macs ist nichts zu tun.

## Proxmox VE sichern

Ein Proxmox (ein Server oder ein ganzer Cluster) ist ein Object. Es gibt drei Wege. Empfohlen ist der erste.

| Weg | Backup-Methode | Übertragen werden | Zusätzlich nötig |
|---|---|---|---|
| Direkt in MatBu | Deduplizierend | nur geänderte Blöcke | nichts, wenn MatBu über HTTPS erreichbar ist; sonst Port 8007 |
| Über einen gemeinsamen Dump-Ordner | Full, Incremental, Differential | der ganze Dump | gemeinsamer Ordner mit Platz für einen vollen Dump |
| In einen Proxmox Backup Server | Proxmox Native (PBS) | nur geänderte Blöcke | ein eigener PBS |

### Direkt in MatBu

MatBu verhält sich gegenüber Proxmox wie ein Proxmox Backup Server. Proxmox liest selbst und schickt von einer laufenden VM nur die Blöcke, die sich seit dem letzten Backup geändert haben (Dirty Bitmap). Nach einem Neustart der VM liest es die Festplatte einmal ganz, schickt aber weiterhin nur Neues. Ein Zwischenspeicher ist nirgends nötig.

**Das Ziel gehört in das Netz von Proxmox.** Proxmox kennt nur die Blöcke der letzten vollständigen Version; reißt die Verbindung ab, schickt es alles seitdem noch einmal. Über eine Leitung, die täglich getrennt wird, kommt ein großes erstes Backup so nie an. Für einen anderen Standort deshalb ein MatBu (Primary oder Secondary) neben Proxmox stellen, dorthin sichern und im Job ein zweites Ziel am anderen Standort wählen: Dieses Kopieren setzt nach einer Unterbrechung fort.

1. **Objects → Object erstellen → Proxmox**, eines je Server oder Cluster, damit sich gleiche VM-Nummern nicht vermischen. Startet Proxmox selbst, reicht der Name. Adresse und API-Token braucht es nur, wenn MatBu starten soll; das Token braucht dann `VM.Audit` und `VM.Backup` für die Gäste sowie `Datastore.AllocateSpace` und `Datastore.Audit` auf dem Storage aus Schritt 3.
2. **Jobs → Job erstellen**: dieses Object, ein Ziel und **Wer startet?** wählen. Aufbewahrung und zweite Kopie stehen im Job. Beide Arten dürfen nebeneinander in dasselbe Ziel sichern; dann gilt die längere Aufbewahrung.
3. Nach dem Speichern zeigt MatBu den Befehl (`pvesm add pbs …`). Auf einem Proxmox-Server als root ausführen. Er enthält Adresse und Token, beim direkten Weg auch den Fingerabdruck; das Token zeigt MatBu nur dieses eine Mal. Statt der Adresse einer Secondary steht dort ein Platzhalter. Später steht der Befehl unter **Jobs → Verbinden**, dort gibt es auch ein neues Token.
4. Startet Proxmox: unter **Datacenter → Backup** einen Job mit dem neuen Storage `matbu-<Name>` anlegen. Startet MatBu: fertig.

**Die Adresse:** Proxmox sendet in der Regel über **HTTPS an die normale Adresse von MatBu**, durch denselben Reverse-Proxy wie die Oberfläche. Ein eigener Port ist dafür nicht nötig, und Proxmox prüft das Zertifikat des Proxys (es muss öffentlich gültig oder dem Proxmox-Server bekannt sein). Unter **Einstellungen → Allgemein → Adresse für Proxmox** lässt sich eine andere eintragen: `https://name` oder `https://name:port` für den Weg über einen Proxy, `name:port` für den direkten Weg. Was der Proxy können muss, steht [weiter unten](#hinter-einem-reverse-proxy).

Nur für den direkten Weg den Port öffnen: in der `docker-compose.yml` von MatBu unter `ports` die Zeile `"8007:8007"` einschalten und mit `docker compose up -d` neu starten. Bei einem Ziel an einer Secondary enthält deren Compose (**Instanzen → Setup & Compose**) den Port, sobald es den Job gibt; dort einmal neu einspielen.

Wiederhergestellt wird in Proxmox selbst: den Storage öffnen, unter **Backups** die Version wählen und **Wiederherstellen**. Einzelne Festplatten (Rohabbild) und die Konfiguration lassen sich auch im Datei-Explorer von MatBu herunterladen.

Alte Versionen löscht MatBu, nicht Proxmox; der Befehl setzt dafür `keep-all=1`. Backups, die Proxmox selbst verschlüsselt (Schlüssel im Storage), nimmt MatBu nicht an, weil es ihren Inhalt nicht prüfen kann.

Läuft auf dem Rechner bereits ein Proxmox Backup Server, ist Port 8007 belegt. Dann bekommt MatBu über `MATBU_PROXMOX_PORT` einen anderen, und im Compose steht außen wie innen dieselbe Nummer (z. B. `"8017:8017"`).

Geprüft ist das an einem echten Proxmox-VE-Server (9.2) mit laufenden Gästen: eine VM mit 32 GB (erstes Backup unter zwei Minuten, jedes weitere wenige Sekunden), ein Container, eine Platte mit 1 TB, Fleecing, die Rückholung einzelner Dateien und die Live-Wiederherstellung. Die wiederhergestellten Gäste starten, ihr Inhalt ist unverändert. Bricht ein Backup ab, startet MatBu dabei neu oder ist das Ziel voll, ist nur dieser Lauf verloren: Der Gast läuft weiter, der Grund steht in der Liste der Läufe, und das nächste Backup gelingt. Ist die Primary gerade nicht erreichbar, reicht die Secondary den Grund bis zu 30 Tage lang nach. Vor dem Produktiveinsatz trotzdem einmal einen eigenen Gast wiederherstellen.

#### Hinter einem Reverse-Proxy

Proxmox schaltet die Verbindung für ein Backup auf ein eigenes Protokoll um (`Upgrade: proxmox-backup-protocol-v1`, HTTP/1.1) und hält sie offen, bis der Gast fertig ist.

- **Caddy** kann das ohne weitere Angaben. Caddy trennt solche Verbindungen aber, wenn seine Konfiguration neu geladen wird; `stream_close_delay 24h` im `reverse_proxy` lässt laufende Backups zu Ende gehen.
- **nginx** braucht `proxy_http_version 1.1`, `proxy_set_header Upgrade $http_upgrade`, `proxy_set_header Connection $connection_upgrade` (wie für WebSockets) und lange Zeiten bei `proxy_read_timeout` und `proxy_send_timeout`.
- Eine Anmeldung, die der Proxy selbst verlangt, muss `/api2/` ausnehmen. Dort prüft MatBu das Token aus dem Befehl.

### Über einen gemeinsamen Dump-Ordner

Im Job unter **Weitere Methoden**, wenn die Dumps als Dateien gebraucht werden.

MatBu startet den nativen `vzdump`-Snapshot auf Proxmox und nimmt die entstandene VMA-/LXC-Datei anschließend in den normalen, wiederaufnehmbaren Backup-Transfer auf. Das funktioniert auch über eine Secondary: Die Secondary verbindet sich ausgehend mit der Primary, startet `vzdump` in ihrem Netz und überträgt nur über diese bestehende Verbindung.

Voraussetzungen:

- API-Token mit mindestens `VM.Audit` und `VM.Backup` für die gewählten Gäste sowie Schreibrecht auf dem Proxmox-Storage
- ein Dump-Storage, dessen `dump`-Verzeichnis sowohl Proxmox als auch die ausführende MatBu-Instanz sehen
- der gemeinsame Dump-Pfad wird im MatBu-Container als `/proxmox-dump` gemountet

Dafür im Compose der ausführenden Instanz (Primary oder Secondary) unter `volumes:` den Dump-Pfad des Hosts eintragen, zum Beispiel:

```yaml
    volumes:
      - web-data:/data
      - /var/run/docker.sock:/var/run/docker.sock:ro
      - /mnt/pve-dump:/proxmox-dump
```

Im Object stehen dafür unter **Dump-Ordner für weitere Methoden** der Storage in Proxmox (z. B. `matbu`) und der Pfad in MatBu (`/proxmox-dump`).

Als Benutzer wird die vollständige Token-ID wie `matbu@pve!backup`, als Passwort das Token-Secret gespeichert. **Selbst signiertes Zertifikat annehmen** schaltet die Prüfung des Zertifikats ab; Proxmox liefert ein solches aus. Der Object-Test prüft API, Token und den lokalen Dump-Mount. Nach erfolgreicher Aufnahme entfernt MatBu nur die von diesem Lauf erzeugte temporäre Dump-Datei.

## Time Machine

Ein Ziel vom Typ „Lokaler Ordner“ nimmt Backups von Macs an. Jeder Mac ist ein Object und bekommt einen Job mit eigener Platzgrenze und eigenem Passwort. Der Mac sieht nur seinen eigenen Ordner und nur so viel Platz, wie seine Grenze hergibt.

### Einrichten

1. Den Port öffnen: in der `docker-compose.yml` unter `ports` die Zeile `"445:445"` einschalten und mit `docker compose up -d` neu starten.
2. **Objects → Object erstellen → Mac**, danach **Jobs → Job erstellen** mit diesem Mac, dem Ziel und der Platzgrenze. Nach dem Speichern zeigt MatBu Name, Passwort und die Schritte am Mac; das Passwort nur dieses eine Mal. Als Grenze ist das Doppelte der Daten auf dem Mac ein guter Wert.
3. Am Mac im Finder **Gehe zu → Mit Server verbinden** öffnen, `smb://<Adresse von MatBu>/MatBu` eingeben, mit Name und Passwort anmelden und das Passwort im Schlüsselbund sichern.
4. In den **Systemeinstellungen → Allgemein → Time Machine** mit **+** das Volume „MatBu“ wählen. Wer dort „Backup verschlüsseln“ einschaltet, dessen Backup kann auch auf dem Server niemand lesen.

**Von selbst gefunden** wird der Server mit dem kleinen Dienst `announce`, der in der `docker-compose.yml` auskommentiert dabei ist. Er braucht das Netz des Rechners, weil Bekanntmachungen (Bonjour) nicht aus dem Docker-Netz hinauskommen. Mit Port 445 geht ohne ihn alles genauso über die Adresse.

**Auf einem NAS** gibt das NAS selbst Ordner frei und belegt Port 445. Dann auf der Seite „Time Machine“ unter **Server → Port ändern** einen anderen einstellen, zum Beispiel 1445, und ihn im Compose außen wie innen eintragen (`"1445:1445"`). **Der Dienst `announce` ist dann Pflicht:** Bei einer Adresse mit Port findet Time Machine sein gespeichertes Passwort nicht wieder. Am Mac deshalb gleich in den Systemeinstellungen mit **+** „MatBu“ auf „MatBu <Name der Instanz>“ wählen. Nur der Finder nimmt auch `smb://<Adresse>:1445/MatBu`.

**An einer Secondary** läuft der Server dort, neben den Macs, und die Backups gehen nicht über die Leitung. Ihr Compose (**Instanzen → Setup & Compose**) enthält den Port und den Dienst `announce`, sobald ein Mac dorthin sichert; dort einmal neu einspielen. Ist die Primary nicht erreichbar, sichern die Macs weiter.

### Wie die Grenze wirkt

- Der Mac bekommt gemeldet: Größe = Grenze, frei = Grenze minus belegter Platz, aber nie mehr, als die Platte wirklich noch hat. Wird es eng, löscht Time Machine von selbst seine ältesten Stände, nur den jüngsten behält es immer.
- Beim Löschen alter Stände wird der Platz erst etwas später frei. Dieses eine Backup kann deshalb mit „nicht genügend Speicherplatz“ enden; das nächste läuft dann durch. Kommt die Meldung immer wieder, ist die Grenze zu klein.
- Die Grenze lässt sich jederzeit ändern und gilt sofort, auch während ein Mac verbunden ist. Unter dem belegten Platz sieht der Mac keinen freien Platz mehr; die Seite zeigt das an.
- **Der Mac hält die Grenze ein, nicht der Server.** Ist kein Platz mehr frei, bricht macOS das Schreiben in das Backup-Image ab. MatBu zählt den belegten Platz dafür alle paar Sekunden neu, bei sehr großen Backups seltener, kurz vor der Grenze wieder öfter. Was der Mac zwischen zwei Zählungen schreibt, kann über die Grenze hinausgehen: bei einem schnellen Netz 1 bis 2 GB, bei sehr großen Backups auch mehr. Dateien, die jemand von Hand auf die Freigabe kopiert, hält die Grenze nicht auf.
- Sind alle Grenzen zusammen größer als der freie Platz der Platte, warnt die Seite.

### Wiederherstellen

Wie bei jedem Time-Machine-Backup: einzelne Dateien am Mac über **Time Machine → Time Machine-Backups durchsuchen**, einen ganzen Mac über den Migrationsassistenten oder die macOS-Wiederherstellung. Dort als Server dieselbe Adresse und denselben Zugang angeben.

### Zweite Kopie und Versionen

Time Machine hält seine Stände in einem einzigen Image. Gegen einen Ausfall der Platte hilft ein normaler Job: Quelle ist dasselbe Object mit dem Ordner `MatBu/time-machine`, Ziel ein anderes, Methode **Deduplizierend**. Schreibt ein Mac gerade, wartet der Job bis zu 24 Stunden auf eine Pause. Hat während des Laufs doch einer geschrieben, steht das im Protokoll, und die Version davon ist vielleicht nicht brauchbar.

### Grenzen

- Das Ziel muss ein Dateisystem mit erweiterten Attributen sein, zum Beispiel ext4, xfs, btrfs oder ZFS. Eingehängte Netzwerkfreigaben gehen nicht; für ein NAS dort eine Secondary starten.
- Ein Mac kann nicht mit zwei Zugängen gleichzeitig verbunden sein, weil beide dieselbe Freigabe öffnen.
- Ein gelöschter Zugang lässt seinen Ordner `<Ziel>/MatBu/time-machine/<Name>` liegen. Ein neuer Zugang mit demselben Namen führt ihn weiter; wer den Platz braucht, löscht den Ordner auf dem Server.
- Fehlt der Ordner eines Zugangs, der schon Backups hatte, legt MatBu keinen neuen an: Meist ist nur die Platte nicht eingehängt.
- Den Server gibt es nur im Docker-Image, das dafür Samba enthält. Er läuft nur, solange es einen aktiven Zugang gibt.
- Geprüft mit macOS 27.2 an einem Mac mini, mit Port 14450 und dem Dienst `announce`: vollständiges Backup mit Time Machine, weitere Backups bis an die Grenze (bei 10 GB höchstens 0,13 GB darüber), Löschen alter Stände und Wiederherstellen einzelner Dateien mit gleicher Prüfsumme. Nicht geprüft: ein verschlüsseltes Backup, das Wiederherstellen eines ganzen Macs und ein Backup über die Adresse statt über den Namen im Netz.

## Computer von Personen

Personen sichern die Dateien ihres eigenen Rechners (Windows, Mac) zu MatBu, ohne Freigabe auf dem Rechner und ohne Admin. Dafür brauchen sie [MatBu Desktop](https://github.com/Real-TTX/MatBuDesktop/releases/tag/release-channel).

### Einrichten

1. **Computer → Vorgabe für neue Personen**: Ziel, Speicherplatz und Aufbewahrung festlegen und einschalten. Für eine einzelne Person geht das unter **Benutzer → Person → Computer sichern**. Der Speicherplatz gilt für alle Computer einer Person zusammen.
2. Der Rechner zeigt einen Code und öffnet MatBu im Browser. Die Person meldet sich an wie sonst auch, vergleicht den Code und wählt **Verbinden**.

### Was gilt

- Computer stehen auch unter Objects und Jobs und führen von dort zu ihrer eigenen Seite.
- Eine Person sieht nur ihre eigenen Computer, Läufe und Dateien. Administratoren und Operatoren sehen Computer, Zustand und Größe aller Personen, aber keine Dateinamen, und können deren Dateien in MatBu nicht öffnen. Wer an das Ziel selbst kommt, kann sie lesen, außer es ist [verschlüsselt](#verschlüsseln).
- Ein verbundener Computer kann Versionen anlegen und lesen, aber nichts löschen und keine Aufbewahrung ändern. Alte Versionen löscht nur MatBu nach der Aufbewahrung, einen Computer mit allen Versionen nur ein Administrator.
- Fehlt gegenüber der letzten Version auffällig viel, bleiben die alten Versionen stehen, bis jemand die Aufbewahrung freigibt.
- Ist der Speicherplatz voll, kommt nichts Neues dazu. Die vorhandenen Versionen bleiben. Blöcke, die zwei Personen gleich haben, liegen nur einmal am Ziel, zählen aber bei beiden.
- **Trennen** macht das Token des Computers sofort ungültig. Verbindet dieselbe Person einen Computer mit demselben Namen wieder, führt er seine Versionen weiter.
- Bricht die Verbindung ab oder startet der Rechner neu, geht derselbe Lauf weiter. Meldet sich ein Computer fünf Minuten nicht, wartet sein Lauf; nach 14 Tagen gilt er als fehlgeschlagen.

### Schnittstelle

`/api/desktop/v1`, mit dem Token des Computers als `Authorization: Bearer` (außer `info`, `device/start` und `device/poll`). MatBu speichert vom Token nur den SHA-256-Wert.

| Endpunkt | Zweck |
| --- | --- |
| `GET info` | Version und Fähigkeiten |
| `POST device/start`, `POST device/poll`, `DELETE device` | verbinden, auf die Bestätigung warten, sich selbst trennen |
| `POST hello` | sich melden; Antwort: Platz, Zustand, letzte Version |
| `POST runs`, `POST runs/{id}/progress`, `POST runs/{id}/finish` | Lauf beginnen oder fortsetzen, Stand melden, abschließen |
| `GET computers`, `POST versions/{id}/session` | eigene Computer mit ihren Versionen, eine davon lesen |
| `GET sessions/{id}`, `POST sessions/{id}/{operation}` | Sitzung mit dem Repository, wie zwischen Primary und Secondary |

## Backup-Methoden

- **Deduplizierend (empfohlen):** gemeinsamer Blockspeicher je Ziel, jede Version vollständig, übertragen wird nur Neues; siehe [Deduplizierende Backups](#deduplizierende-backups).
- **Full:** jedes Mal ein eigenständiges Archiv; einfach, aber höchster Speicher- und Transferbedarf.
- **Forward Incremental:** vergleicht gegen den letzten Stand und überträgt nur neue SHA-256-Chunks.
- **Differential:** vergleicht jeden Lauf gegen die feste Baseline; ein Restore benötigt logisch nur Baseline und gewünschten Stand.
- **Reverse Incremental:** hält `current` als direkt lesbaren aktuellen Stand und versioniert ersetzte Chunks im Repository.
- **Proxmox Native (PBS):** PVE schreibt VM-Disks blockbasiert und Container dateibasiert direkt in einen bereits in PVE konfigurierten PBS-Storage. MatBu orchestriert und protokolliert den Lauf, liegt aber nicht im Datenpfad.

Forward Incremental, Differential und Reverse Incremental verwenden 4, 8, 16 oder 32 MiB große Chunks, deduplizieren identische Inhalte und behalten Manifest, Parent, Baseline und Chain-Tiefe pro Snapshot. Bei Verbindungsabbruch bleiben geprüfte Chunks und Transfer-Checkpoints erhalten; der nächste Versuch setzt fehlende Daten fort. Unveränderte Dateien auf einem SMB-Ziel werden dort geprüft, ohne sie in den Cache zu kopieren; beim Schreiben liegt immer nur eine Datei im Cache.

### Native PBS-Konfiguration

Für native PVE→PBS-Jobs wird ein Ziel-Object vom Typ **Proxmox Backup Server** angelegt, mit Adresse, Datastore und dem **Namen des Storages in Proxmox**, unter dem derselbe Datastore in PVE eingerichtet ist. Namespace ist optional. Die Methode steht im Job unter **Weitere Methoden**.

Quelle und PBS-Ziel müssen derselben MatBu-Instanz zugeordnet sein. Bei einer Secondary startet diese den PVE-Task über ihre ausgehende Verbindung und sendet während langer Backups Heartbeats. Das PBS-Token benötigt Leserechte für Datastore-Status und Snapshots sowie die Berechtigung zum Entfernen abgelaufener Snapshots; das PVE-Token benötigt die Rechte zum Starten von `vzdump`. MatBu wendet die Task-Retention ausschließlich auf die nach dem Backup eindeutig katalogisierten Snapshots dieses Tasks an, überträgt diese Retention bei Bedarf über die ausgehende Secondary-Verbindung und protokolliert das Ergebnis im Job. Fremde Snapshots und ganze Backup-Gruppen werden nicht angetastet. Ein MatBu-Datei-Explorer für PBS-VM-Images wird erst angeboten, sobald der PBS-File-Restore vollständig integriert ist.

Secondary-Command-Payloads werden mit den persistenten Data-Protection-Schlüsseln verschlüsselt gespeichert. API-Token und SMB-Passwörter liegen dadurch auch während wartender oder wiederaufzunehmender Remote-Jobs nicht im Klartext in SQLite.

## Live-Fortschritt und Job-Abbruch

Laufende Jobs zeigen ihren Fortschritt in Echtzeit. Auf der Detailseite gibt es einen Gesamtbalken mit Prozent, durchschnittlicher Geschwindigkeit und geschätzter Restzeit (ETA) sowie bei den älteren Methoden drei getrennte Pipeline-Stufen – **Lesen & Komprimieren**, **Überträgt** und **Schreibt Ziel** – jeweils mit Prozent, Bytes und *momentaner* Geschwindigkeit (gleitendes Fenster statt Durchschnitt seit Start). Deduplizierende Läufe zeigen, wie viel mit dem Ziel verglichen ist, wie viel davon aus der Quelle gelesen und wie viel neu gespeichert wurde; bei Proxmox folgen die Zahlen, sobald die Gäste fertig sind. Ein Phase-Badge zeigt den aktuellen Zustand, inklusive „Lesen pausiert – Übertragung langsam", wenn die Backpressure greift. Liste und Dashboard zeigen den Gesamtbalken samt Speed/ETA/Phase. Die Aktualisierung erfolgt per Polling (Liste/Dashboard alle 2 s, Detailseite jede Sekunde); ein laufendes Kommando meldet zusätzlich in kurzen Abständen Heartbeats, damit lange, aber lebende Transfers nicht fälschlich als abgebrochen gelten.

Die Quellgröße wird parallel zum Transfer ermittelt, sodass Lesen und Übertragen sofort starten und die Prozent-/ETA-Werte nachgeliefert werden, sobald die Größe feststeht: bei den älteren Methoden für LocalFolder-Quellen, bei der ersten deduplizierenden Version für jede Art von Quelle.

Laufende und wartende Ausführungen lassen sich über den Abbrechen-Button in Liste, Dashboard und Detailseite stoppen (Administratoren und Operatoren; nicht für reine Benutzer-Rollen). Ein Abbruch ist grazil: der Lauf endet im Zustand **Abgebrochen** ohne automatischen Retry, Teilartefakte (Quell-Cache, Ziel-Checkpoint, Konsistenz-Lease) werden aufgeräumt, und ein auf einer Secondary laufendes Kommando wird über den Fortschritts-Kanal ebenfalls abgebrochen. Der Abbruchwunsch wird persistiert und überlebt einen Worker-Neustart.

## Transfer-Cache und Backpressure

Dieser Abschnitt gilt für die älteren Methoden (Full, Incremental, Differential). Deduplizierende Backups brauchen keinen Transfer-Cache.

Beim Gateway-Streaming baut die Secondary das Quellarchiv in einen lokalen Transfer-Cache (`<data>/transfer-cache`) und überträgt es parallel. Eine **Backpressure** drosselt den Archiv-Build, wenn der noch nicht übertragene Rückstand eine Schwelle übersteigt, und bereits übertragene Cache-Bereiche werden per Sparse-File-Hole-Punching physisch freigegeben. Dadurch bleibt der Cache-Bedarf der Secondary nahe am Rückstand statt bei der vollen Archivgröße.

Auf den Primary-Empfangspfaden verhindert ein Free-Space-Guard, dass der Cache-Datenträger vollständig vollläuft: Unterschreitet der freie Platz die Sicherheitsreserve, wird der Transfer kontrolliert und wiederaufnehmbar abgebrochen statt mit einem harten „kein Speicherplatz"-Fehler.

Bei einem **LocalFolder-Ziel auf der Primary** schreibt der Empfang die eintreffenden Chunks **direkt in die Zieldatei**, ohne eine zweite vollständige Kopie im Transfer-Cache zu halten. Der Primary-Footprint entspricht damit 1× der Archivgröße (nur die Zieldatei) statt vormals ~2×; die Integrität wird durch erneutes Lesen und SHA-256-Prüfung der fertigen Zieldatei vor dem atomaren Umbenennen sichergestellt.

Bei einem **SMB-Ziel auf der Primary** wird das Archiv jetzt ebenfalls **direkt auf die Freigabe gestreamt** — offset-adressiert über eine reine .NET-SMB-Implementierung (SMBLibrary), ohne lokale Zwischenkopie. Der Wiederaufnahme-Offset ist die Remote-Dateigröße; vor dem atomaren Umbenennen wird die fertige Remote-Datei zur SHA-256-Prüfung noch einmal gelesen. Damit braucht auch ein SMB-Backup keinen lokalen Cache-Platz mehr. Das SMB-Streaming lässt sich unter **Einstellungen → Transfer & Speicher** abschalten; dann sammelt die Primary das Archiv zuerst vollständig im Transfer-Cache.

Große VM-Archive laufen so auf LocalFolder- **und** SMB-Zielen auch dann durch, wenn der Transfer-Cache-Datenträger kleiner als das Archiv ist.

### Unterbrechungen

- **Leitung kurz weg:** Eine tote Verbindung fällt nach etwa einer halben Minute auf, und die Arbeit geht spätestens etwa 30 Sekunden nach der Rückkehr weiter. Deduplizierende Backups, Restores und Proxmox-Backups überbrücken so bis zu 30 Minuten. Bei den älteren Methoden wiederholt die Secondary den betroffenen Block, bis das Kommando nach dem Idle-Timeout endet. Kam er schon an, erkennt die Primary das am Offset; nichts wird doppelt geschrieben.
- **Standort länger nicht erreichbar:** Der Job wartet („Wartet auf <Standort>“), egal wie lange, und geht wenige Sekunden nach der Rückkehr von selbst weiter. Das kostet keinen Versuch, hält keinen anderen Job auf, übersteht einen Neustart und lässt sich abbrechen. Nach einer Stunde kommt einmal eine Benachrichtigung. Reißt derselbe Lauf mehr als fünfmal ab, ohne weiterzukommen, zählt das als Fehler. Wurden bei den älteren Methoden inzwischen Quelle, Auswahl oder Komprimierung des Jobs geändert, beginnt ein neuer Lauf.
- **Versuche** (Tab „Aufbewahrung“ im Job) zählen nur echte Fehler. Jeder geplante oder von Hand ausgelöste Start hat wieder alle Versuche, auch wenn er einen gescheiterten Lauf fortsetzt.
- **Neustart von Secondary, Primary oder NAS:** Der Lauf geht am Stand des Ziels weiter. Die Secondary archiviert die Quelle neu und vergleicht den Anfang per SHA-256 mit dem, was schon am Ziel liegt. Nur wenn beides gleich ist, wird fortgesetzt; hat sich die Quelle geändert, beginnt der Transfer von vorn (steht im Protokoll als „Fortsetzen“). Liegen Quelle und Ziel an derselben Secondary, beginnt der Lauf nach deren Neustart immer von vorn; dabei geht nichts über die Leitung.
- **Stromausfall:** „Abgeschlossen“ heißt, dass das Archiv auf dem Datenträger liegt; erst danach werden alte Versionen gelöscht. Ein unvollständiges Archiv im Zwischenspeicher wird neu erstellt, ein unlesbarer Katalog kommt aus `.matbu/manifests` am Ziel. Unlesbare Einstellungen gelten als nicht eingerichtet, das Dashboard nennt sie. Eine unlesbare Schlüsseldatei in `/data/keys` heißt danach `….unreadable`; ist es die einzige, müssen die Passwörter neu eingegeben werden.
- **Ein Lauf ohne Lebenszeichen** endet nach dem Idle-Timeout, solange die Secondary erreichbar ist. Hängt eine Quelle oder ein Ziel (etwa eine eingefrorene Freigabe), endet der Lauf nach dem Build-Stall-Fenster mit dem Grund; die Secondary bleibt dabei erreichbar.
- **Mehrere Aufträge an einer Secondary:** Deduplizierende Läufe, Restores und das Durchsuchen von Ordnern laufen nebeneinander, die älteren Methoden nacheinander.
- **Endprüfung großer Archive:** Sie läuft auf der Primary im Hintergrund, die Secondary fragt nach. Kein HTTP-Request bleibt dafür länger als 20 Sekunden offen, auch nicht hinter einem Reverse-Proxy.

Ein Reverse-Proxy vor der Primary muss Anfragen bis 33 MiB durchlassen (Blockgröße 32 MiB), für den Katalog sehr großer Quellen entsprechend mehr.

### Transfer- & Speicher-Einstellungen (UI)

Die Feineinstellungen für Transfer, Backpressure und Speicherplatz-Schutz werden im UI unter **Einstellungen → Transfer & Speicher** (Admin) gepflegt und im Datenvolumen (`/data/transfer-settings.json`) gespeichert — dieselben Werte werden von der Web- **und** der Worker-Instanz gelesen. Die früheren `MATBU_*`-Umgebungsvariablen dienen nur noch als **Startwert**, falls noch keine UI-Werte gespeichert wurden.

| Einstellung | Standard | Wirkung |
| --- | --- | --- |
| Backpressure-Stopp (MiB) | 512 | Rückstand, ab dem der Archiv-Build pausiert wird |
| Backpressure-Weiter (MiB) | 128 | Rückstand, bis zu dem gedrained wird, bevor der Build fortsetzt |
| Sparse-Cache | an | aus deaktiviert das Hole-Punching des Transfer-Caches |
| SMB-Streaming | an | aus sammelt das Archiv zuerst im Transfer-Cache der Primary, statt es direkt auf die Freigabe zu schreiben |
| Mindest-Reserve (GiB) | 0 = automatisch (1/20 der Platte, 512 MiB–5 GiB) | Sicherheitsreserve für Free-Space-Guard und Archiv-Build |
| Cache-Aufbewahrung (Std.) | 168 (7 Tage) | Aufbewahrung verwaister Transfer-Cache-Dateien |
| Protokolle aufbewahren (Tage) | 180 | Alter, ab dem die Protokollschritte beendeter Läufe gelöscht werden; Läufe und Backupversionen bleiben |
| Idle-Timeout (Sek.) | 120 | So lange darf ein Kommando einer erreichbaren Secondary ohne Fortschritt bleiben; bei den älteren Methoden auch, wenn sie nicht erreichbar ist |
| Heartbeat-Intervall (Sek.) | 10 | Keepalive-Intervall während langer Build-/Schreibphasen |
| Build-Stall-Fenster (Sek.) | 1800 | Obergrenze ohne beobachtbaren Fortschritt; danach endet jeder Lauf und jeder Restore, dessen Quelle oder Ziel nicht mehr antwortet; für das Abschließen einer Version gilt das Vierfache |

Die zugehörigen `MATBU_*`-Variablen (`MATBU_TRANSFER_BACKLOG_HIGH_MIB`, `MATBU_TRANSFER_BACKLOG_LOW_MIB`, `MATBU_TRANSFER_SPARSE_CACHE`, `MATBU_SMB_STREAMING`, `MATBU_MIN_FREE_SPACE_GIB`, `MATBU_TRANSFER_CACHE_RETENTION_HOURS`, `MATBU_SECONDARY_COMMAND_IDLE_TIMEOUT_SECONDS`, `MATBU_SECONDARY_HEARTBEAT_SECONDS`, `MATBU_SECONDARY_BUILD_STALL_SECONDS`) werden weiterhin als Startwerte akzeptiert, sind für den Betrieb aber nicht mehr erforderlich.

### Allgemeine Einstellungen (UI)

Die Zeitzone für den Backup-Zeitplan wird unter **Einstellungen → Allgemein** (Admin) gewählt und im Datenvolumen (`/data/general-settings.json`) gespeichert. Tägliche/wöchentliche Zeitpläne werden in dieser Zeitzone interpretiert, und die Oberfläche zeigt alle Zeiten in ihr an (Standard `Europe/Berlin`), unabhängig von der Zeitzone des Containers. Die Variable `MATBU_TIME_ZONE` dient nur noch als Startwert.

Auf derselben Seite steht die **Adresse für Proxmox** (siehe [Direkt in MatBu](#direkt-in-matbu)). Leer gilt `MAT_PUBLIC_URL`, sonst die HTTPS-Adresse, unter der MatBu gerade geöffnet ist.

## Monitoring-API

Nach Admin-Login kann das Token ueber `GET /api/monitoring/token` abgerufen werden. Der Health-Endpunkt ist anschliessend ohne Session-Cookie nutzbar:

```http
GET /api/monitoring/health
X-MatBu-Token: <monitoring-token>
```

Der Endpunkt antwortet mit `200 Healthy`, wenn alle Objects erreichbar sind, kein Task aktuell im Fehlerzustand steht, innerhalb der letzten 24 Stunden kein Job fehlgeschlagen ist und keiner länger als eine Stunde auf einen Standort wartet. Bei Problemen wird `503 Degraded` mit den betroffenen Objects, Tasks und der Anzahl aktueller Jobfehler (`jobs.failed`) und wartender Jobs (`jobs.waiting`) geliefert. Ein Admin kann das Token mit `POST /api/monitoring/token/regenerate` rotieren. Das Token liegt persistent im Volume unter `/data/monitoring.token`.

## Plattform-API

MatBu erfüllt den Plattform-Vertrag der Mat-Apps (MatDesign `docs/PLATFORM.md`, Vertrag 2, Paket MatPlatform 2.4.0 als Kopie in `MatPlatform/`). Mattiverse und andere Apps können MatBu darüber anzeigen, überwachen, einrichten und bedienen, ohne MatBu zu kennen. MatBu nutzt optional die Anmeldung über MatIdentity (`identity.oidc`) und die Mail über MatSMTP (`mail.smtp`); **Einstellungen → Verbindungen** zeigt beides, wie es eingerichtet ist (durch die Variablen eines Brokers wie Mattiverse oder von Hand) und nimmt Werte von Hand an (gespeichert in `/data/matplatform`, nur für Administratoren).

| Endpunkt | Zweck | Zugang |
| --- | --- | --- |
| `GET /api` | Selbstbeschreibung (MatApiDefinition): Seiten, Kacheln, Einstellungen, Aktionen, Rollen | anonym |
| `GET /api/health` | `ok`, `degraded` oder `down` mit den Prüfungen `database`, `backups`, `objects`, ggf. `secondaries`; HTTP 503 nur bei `down` | anonym |
| `GET /api/state`, `GET /api/state/{key}` | Werte der Kacheln | `X-Api-Key` oder Token |
| `GET /api/configure`, `PUT /api/configure` | die wenigen Grundeinstellungen | `X-Api-Key` oder Token |
| `POST /api/actions/{id}` | Aktion ausführen | `X-Api-Key` oder Token |

- **Kacheln:** aktive Backup-Jobs, Ergebnis des letzten Backups (Status), letztes erfolgreiches Backup, nächster geplanter Lauf, laufende Ausführungen, Fehlschläge der letzten 24 Stunden, belegter Backup-Speicher (inkl. Versionen), Objekte mit Warnung.
- **Einstellungen:** Zeitzone des Zeitplans sowie Webhook- und E-Mail-Benachrichtigung (SMTP-Server, Port, Benutzer, Passwort, Absender, Empfänger). Es gelten dieselben Regeln wie auf den Seiten **Einstellungen → Allgemein** und **Benachrichtigungen**; das SMTP-Passwort wird nie zurückgegeben (`{"isSet": true}`), `""` löscht es. Alles Weitere bleibt in der Oberfläche.
- **Aktionen:** MatBu öffnen, Ausführungen öffnen, **Alle Backups jetzt starten** (plant jeden aktiven Job sofort ein; bereits geplante oder laufende Jobs bleiben unverändert), alle Einstellungen, Benachrichtigungen.
- **Rollen:** `admin`, `operator`, `user` (nur lesen).

Die Plattform-Endpunkte liegen neben MatBus eigener API; deren Pfade (`/api/tasks`, `/api/objects`, `/api/monitoring/...`, `/api/gateway/...`, `/api/secondary/...`, `/api/auth/...`) und Zugänge (Session, Monitoring-Token, Instanz-Token der Secondaries) bleiben unverändert. `MAT_API_KEY` öffnet nur die Plattform-Endpunkte. Der Docker-`HEALTHCHECK` des Images ruft `/api/health` auf; `/health` antwortet weiterhin.

### Anmeldung über MatIdentity

Ist `MATIDENTITY_AUTHORITY` gesetzt, leitet die Anmeldeseite direkt zu MatIdentity weiter (OpenID Connect, Authorization Code mit PKCE). Der lokale Zugang bleibt unter `/Login?local=1` erreichbar, z. B. wenn MatIdentity nicht erreichbar ist (dann zeigt die Anmeldeseite das lokale Formular mit einem Hinweis). Die Person wird über `sub` ihrem lokalen Benutzer zugeordnet; bei der ersten Anmeldung entsteht ein neuer Benutzer. Gibt es schon einen noch nicht verknüpften Benutzer, dessen Benutzername die E-Mail-Adresse ist, wird er **nicht** allein über die Adresse verknüpft (jeder kann einen Benutzer mit beliebigem Namen anlegen; sonst könnte jemand die Adresse eines anderen vorab belegen und ihn bei dessen erster Anmeldung in sein eigenes Konto holen). Stattdessen landet die Person auf `/Login?local=1&link=1` und meldet sich dort einmal mit dem Passwort dieses Benutzers an; erst dann bekommt er den `sub` (und die Rolle aus MatIdentity), und das Log vermerkt „linked with MatIdentity“. Meldet sich dort ein anderer Benutzer an, wird nichts verknüpft. Die offene Verknüpfung liegt höchstens 10 Minuten in einem geschützten Cookie und lässt sich mit „Abbrechen“ verwerfen. Die Verknüpfung geschieht nur über die Anmeldeseite, nicht über `/api/auth/login`. Liefert MatIdentity die Rolle (`admin`, `operator`, `user`), folgt MatBu ihr bei jeder Anmeldung; sonst gilt die Rolle aus der Benutzerverwaltung (neue Benutzer: `user`). Die Abmeldung beendet auch die Sitzung bei MatIdentity. Umgekehrt beendet MatIdentity die MatBu-Sitzung, wenn sich die Person dort abmeldet oder ein Administrator ihre Sitzungen beendet (Back-Channel-Logout, seit MatPlatform 1.4.0): MatIdentity schickt ein signiertes Logout-Token an `POST /signout-backchannel`, MatBu löscht die Sitzung mit dieser `sid` (ohne `sid` alle Sitzungen des Benutzers), und die nächste Anfrage ist abgemeldet. In MatIdentity sind als Adressen `/signin-oidc` (Anmeldung), `/signout-callback-oidc` (Abmeldung) und `/signout-backchannel` (Back-Channel-Logout) einzutragen. Ohne `MATIDENTITY_AUTHORITY` verhält sich MatBu wie bisher.

| Variable | Standard | Wirkung |
| --- | --- | --- |
| `MATBU_ADMIN_PASSWORD` | leer (`admin`) | Passwort des Administrators `admin`, den eine frische Installation anlegt; Mattiverse setzt einen erzeugten Wert. Ein bestehendes Konto wird nie geändert |
| `MAT_API_KEY` | leer (aus) | Schlüssel für `X-Api-Key` auf `/api/state`, `/api/configure`, `/api/actions`; Mattiverse setzt ihn |
| `MATIDENTITY_AUTHORITY` | leer (aus) | Adresse von MatIdentity, z. B. `https://id.example.com`; gesetzt = Anmeldung über MatIdentity |
| `MATIDENTITY_CLIENT_ID` | `matbu` | Client von MatBu in MatIdentity (auch Audience der Tokens auf `/api`) |
| `MATIDENTITY_CLIENT_SECRET` | leer | Secret dieses Clients |
| `MATIDENTITY_INTERNAL_URL` | leer | optional: Adresse, unter der MatBu MatIdentity innerhalb von Docker erreicht (z. B. `http://matidentity:2300`) |
| `MATSMTP_HOST` | leer (aus) | Adresse von MatSMTP, in Docker der Containername (`mattiverse-matsmtp-matsmtp`); gesetzt = alle E-Mails von MatBu gehen über MatSMTP (siehe „Benachrichtigungen“) |
| `MATSMTP_PORT` | `2025` | SMTP-Port von MatSMTP |
| `MATSMTP_USERNAME` | leer | Relay-Benutzer von MatBu in MatSMTP (SMTP AUTH); leer = ohne Anmeldung |
| `MATSMTP_PASSWORD` | leer | Passwort dieses Benutzers (Secret) |
| `MATSMTP_FROM` | leer | Absender aller E-Mails von MatBu, z. B. `matbu@example.com`; leer = der eigene Absender |
| `MATSMTP_TLS` | `none` | `none`, `starttls` oder `tls` (TLS ab dem ersten Byte); im Docker-Netz genügt `none` |
| `MAT_FRAME_ANCESTORS` | leer (aus) | Ursprünge, die MatBu in einem Frame zeigen dürfen (z. B. `https://mattiverse.example.com`); Mattiverse setzt es für sein Fenster |

Keine dieser Variablen ist erforderlich. Secondaries und der Worker-Container brauchen sie nicht.

## Benachrichtigungen

Unter **Einstellungen → Benachrichtigungen** (im Menü unter **Verwaltung**) können Administratoren Webhook- und SMTP-Benachrichtigungen konfigurieren und getrennt testen. MatBu kann erfolgreiche und fehlgeschlagene Backup- sowie Restore-Jobs melden. Ein Fehler wird gemeldet, wenn kein weiterer Versuch geplant ist; wartet ein Job länger als eine Stunde auf einen Standort, wird das einmal gemeldet. Webhooks erhalten JSON mit dem Ereignis (`JobSucceeded`, `JobFailed` oder `JobWaiting`), Job, Route, Größen, Ziel und Fehlerdetails. Zustellungen werden in SQLite protokolliert, bei Fehlern bis zu dreimal wiederholt und nach einem Container-Neustart nicht doppelt versendet. Das SMTP-Passwort wird verschlüsselt in `/data/notifications.json` gespeichert; die Data-Protection-Schlüssel liegen ebenfalls im persistenten Volume.

**Mail über MatSMTP.** Installiert Mattiverse MatSMTP, setzt es die `MATSMTP_*`-Variablen (siehe Tabelle oben). Dann gehen alle E-Mails von MatBu (Job-Benachrichtigungen und Test-E-Mail) über MatSMTP, mit dessen Server, Port, Verschlüsselung, Relay-Benutzer und dem Absender `MATSMTP_FROM`. Auf der Seite **Benachrichtigungen** stehen die SMTP-Felder (Host, Port, Benutzer, Passwort, Absender, TLS) dann ausgegraut mit einem Satz, wohin die E-Mails gehen; das Passwort wird nie angezeigt. In `/api/configure` sind diese Felder `fixed: true`, eine Änderung beantwortet `PUT /api/configure` mit `400`. E-Mail an/aus, Empfänger und Ereignisse bleiben einstellbar. Die eigenen SMTP-Einstellungen bleiben gespeichert und gelten wieder, sobald die Variablen fehlen; ohne sie verhält sich MatBu wie bisher.

## Anwendungskonsistente Docker-Backups

Full-Jobs können optional Docker-Container nur während der lokalen Quellaufnahme pausieren oder Pre-/Post-Kommandos über `/bin/sh -c` innerhalb eines Containers ausführen. Bei einer Quelle auf einer Secondary wird die Konsistenzsteuerung dort lokal ausgeführt. Gesendet wird schon während der Aufnahme: Ist die Leitung langsamer als die Quelle, bleibt die Anwendung angehalten, bis nur noch der Rückstand der Backpressure (512 MiB) zu übertragen ist. Jeder Schritt erscheint im Jobprotokoll. Aktive Leases werden verschlüsselt im jeweiligen Datenvolume gespeichert und nach einem Worker- oder Secondary-Neustart automatisch bereinigt, damit pausierte Anwendungen und Post-Hooks wieder freigegeben werden. Gelingt eine Freigabe nicht, versucht MatBu sie jede Minute wieder. Ein Container, der schon vor dem Backup pausiert war, bleibt pausiert. Die Konfiguration ist Administratoren vorbehalten; Kommandotexte werden nicht in die Jobhistorie kopiert.

## Zugang und Produktionshinweise

Bei einer neuen Development- oder Produktionsdatenbank lautet der initiale lokale Zugang `admin` / `admin`. Das Passwort kann später in der Benutzerverwaltung geändert werden. Anmeldeversuche sind auf fünf Versuche pro Minute und Quell-IP begrenzt. Sessions bleiben über Container-Neustarts erhalten, weil Datenbank und Data-Protection-Schlüssel im persistenten Volume liegen.

Vor der Freigabe müssen mindestens ein erfolgreicher Backup- und Restore-Lauf pro tatsächlich eingesetztem Object-Typ durchgeführt werden. Für Proxmox VE (auch beim direkten Sichern in MatBu) und PBS benötigt dieser Test echte Testendpunkte und API-Token; reine Unit-Tests ersetzen diesen Infrastrukturtest nicht.

## Tests

Die schnellen Kernlogik-Tests laufen mit:

```powershell
dotnet test tests/MatBu.Tests/MatBu.Tests.csproj
```

Der Time-Machine-Server wird mit echtem Samba und Avahi in einem Wegwerf-Container geprüft (Docker nötig; ohne ihn werden diese Tests übersprungen):

```bash
tests/timemachine/run.sh
```

Der isolierte End-to-End-Lauf baut Primary, Worker und Secondary neu, verwendet Port `9294`, prüft Gateway-Backup, Secondary-Ausfall, Wiederaufnahme sowie Docker-Pause-Cleanup und entfernt danach nur seine eigenen Volumes:

```powershell
powershell -ExecutionPolicy Bypass -File tests/e2e/Run-MatBuE2E.ps1
```
