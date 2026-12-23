# Aufbau eines MatBu-Repositorys

Diese Beschreibung reicht aus, um eine Sicherung ohne MatBu zu lesen. Sie gilt für `formatVersion` 1. Der Code dazu liegt in [`MatBu.Repository`](../MatBu.Repository) und [`Services/Repository`](../Services/Repository).

Ein Repository liegt im Ziel unter `MatBu/repository/`. Zahlen in Binärdateien sind Little Endian, Texte UTF-8, Zeiten UTC. `SHA-256` steht in Texten als 64 kleine Hex-Zeichen.

| Pfad | Inhalt |
|---|---|
| `repository.json` | Kennung des Repositorys, einmal beim Anlegen geschrieben |
| `snapshots/<yyyyMMddTHHmmssZ>-<Kennung>.json` | eine Datei je Version |
| `packs/<xx>/<SHA-256>.pack` | die Blöcke; `xx` sind die ersten zwei Zeichen des Namens |
| `owner/<Zähler>-<Start>.json` | welches MatBu zuletzt geschrieben hat; der höchste Zähler gilt |
| `marks/<Kennung>-<Zähler>.json` | Notiz und Schutz einer Version; der höchste Zähler gilt |
| `incoming/` | Dateien, die gerade geschrieben werden (`*.partial`) |
| `trash/<yyyyMMdd>/` | Gelöschtes, bleibt drei Tage; „Speicher freigeben“ leert den Ordner sofort |

Kein Name wird je mit anderem Inhalt neu verwendet. Jede Datei entsteht unter `incoming/`, wird zurückgelesen, verglichen und erst dann umbenannt. Die Datei der Version kommt zuletzt: Gibt es sie, sind alle Blöcke da, die sie nennt.

Kennt der Index eine Version noch, deren Datei im Papierkorb liegt, gilt sie als gelöscht. Fehlt die Datei auch dort, schreibt MatBu sie aus der Kopie im Index neu.

Notiz und Schutz stehen im Index und im Ziel, jeweils mit der Nummer der Änderung. Bei jedem Öffnen vergleicht MatBu beide: Die höhere Nummer gilt, eine fehlende Datei schreibt es nach. Ohne Datei hat eine Version weder Notiz noch Schutz.

Den Index auf dem Server (`/data`) baut MatBu aus diesen Dateien jederzeit neu auf. Nur eines steht nicht auch im Ziel: welche Versionen jemand absichtlich gelöscht hat. Ging der Index eines zweiten Repositorys verloren, bekommt es solche Versionen beim nächsten Kopieren noch einmal, solange das erste sie hat.

## Block

Ein Block heißt nach dem SHA-256 seines unverpackten Inhalts und ist höchstens 16 MiB groß. Gleicher Inhalt ist derselbe Block, egal aus welcher Datei, Version oder VM.

- **Dateien** werden dort geschnitten, wo der Inhalt es vorgibt (`fastcdc-1`), Blöcke von 256 KiB bis 4 MiB, meist etwas über 1 MiB. Dadurch bleiben nach einer Einfügung am Dateianfang alle späteren Blöcke gleich.
- **Festplatten von Proxmox** kommen in festen Blöcken zu 4 MiB, Container so, wie der Proxmox-Client sie schneidet.

### Schnittregel `fastcdc-1`

Tabelle `gear` mit 256 Werten: `gear[b]` = die ersten 8 Byte (Little Endian) von SHA-256 über den Text `matbu-gear-1`, gefolgt vom Byte `b`. Ab Position 256 KiB gilt für jedes Byte `hash = (hash << 1) + gear[byte]` (64 Bit, Beginn mit 0). Geschnitten wird nach dem Byte, bei dem gilt:

- vor 1 MiB: `hash & 0xFFFFFC0000000000 == 0`
- ab 1 MiB: `hash & 0xFFFFC00000000000 == 0`
- spätestens nach 4 MiB

Zum Lesen braucht man die Regel nicht. Wer schreibt, muss sie genau einhalten, sonst wird nichts wiedererkannt.

## Blockdatei (`.pack`)

Etwa 32 MiB groß, benannt nach dem SHA-256 der ganzen Datei. Daten und Verzeichnisse liegen in getrennten Blockdateien.

| Teil | Länge | Inhalt |
|---|---|---|
| Kopf | 16 | `MBPACK01`, Art (1 = Daten, 2 = Verzeichnisse), 7 Nullbytes |
| Blöcke | je 48 + Länge | siehe unten |
| Tabelle | je Block 52 | Name (32), Beginn des Blocks in der Datei (8), Länge unverpackt (4), Länge gespeichert (4), Kodierung (1), 3 Nullbytes |
| Ende | 64 | Anzahl (4), Länge der Tabelle (4), SHA-256 der Tabelle (32), Beginn der Tabelle (8), 8 Nullbytes, `MBPEND01` |

Vor jedem Block stehen 48 Byte: `MBCK`, Kodierung (1), Art (1), 2 Nullbytes, Länge unverpackt (4), Länge gespeichert (4), Name (32). Kodierung 0 heißt unverändert, 1 heißt Zstandard. Weil jeder Block seinen Kopf selbst trägt, lässt sich auch eine Blockdatei ohne ihr Ende von vorn nach hinten lesen.

## Version (`snapshots/*.json`)

Zwei Zeilen: das JSON der Version in einer Zeile, darunter der SHA-256 dieser Zeile (ohne Zeilenende).

```jsonc
{
  "formatVersion": 1,
  "id": "…32 Hex-Zeichen…",
  "repositoryId": "…",
  "kind": "files",                       // oder "proxmox"
  "group": "task/<Kennung des Jobs>",    // oder "pve/<Zugang>/vm/100": Versionen einer Gruppe lösen einander ab
  "createdUtc": "2026-12-22T01:00:00+00:00",
  "source": { "kind": "…", "name": "…", "location": "…", "selection": [] },
  "task": { "name": "…", "schedule": "…", "retentionDays": 30, "keepAtLeast": 3 },
  "stats": { "files": 3, "bytes": 3500005, … },
  "unreadFolders": [ "geheim" ],         // fehlt meist: Ordner, deren Inhalt nicht gelesen werden konnte und fehlt
  "manifest": [ { "dir": "", "name": "brief.txt", "hash": "<Block>", "raw": 812 }, … ]
}
```

Zugangsdaten stehen nie darin. Unbekannte Felder werden übergangen.

`owner` steht nur bei Versionen vom Computer einer Person: eine zufällige Kennung dieser Person, kein Name. Eine Sitzung mit Kennung sieht nur Versionen mit derselben Kennung und erfährt nicht, ob jemand anderes denselben Block schon hat; sie muss ihn selbst schicken. Wer welche Blöcke hat und wie viel Platz das ist, steht im Index auf dem Server und wird aus den Versionen wieder aufgebaut.

### Dateien: das Verzeichnis

`manifest` nennt der Reihe nach die Blöcke des Verzeichnisses. `dir` und `name` sind der erste Eintrag im jeweiligen Block, so findet man einen Ordner, ohne alles zu lesen. Unverpackt ist ein solcher Block Text mit einer Zeile JSON je Eintrag:

| Feld | Bedeutung |
|---|---|
| `d`, `n` | Ordner (ohne führendes `/`, oberste Ebene leer) und Name |
| `t` | `f` Datei, `d` Ordner, `l` symbolischer Link, `h` weiterer Name derselben Datei, `p` Pipe, `k` Gerätedatei |
| `s` | Größe in Byte (fehlt bei 0) |
| `m`, `c` | geändert, Zeitpunkt der letzten Änderung des Eintrags selbst; Nanosekunden seit 1970 |
| `i` | Inode oder Datei-Kennung der Quelle |
| `o`, `u`, `g` | Rechte, Besitzer, Gruppe (Linux) |
| `a` | DOS-Attribute (Windows, SMB) |
| `l` | Ziel des Links, bei `h` der Pfad der ersten Datei in dieser Version |
| `k` | Gerätenummer |
| `x` | erweiterte Attribute, Werte in Base64 |
| `w` | Hinweis, z. B. dass die Datei während der Sicherung geändert wurde |
| `b` | der Inhalt: abwechselnd Block und dessen Länge, `["<Block>", 1048576, "<Block>", 5120]` |
| `bl` | bei sehr langen Dateien stattdessen Blöcke, die Blocklisten enthalten |

Reihenfolge: Ordner für Ordner, ein Ordner vor denen in ihm, darin nach Namen. Verglichen werden UTF-16-Zeichen nach ihrem Wert, dabei steht `/` vor allen anderen.

Eine Blockliste beginnt mit `MBLIST01`, danach je Block 32 Byte Name und 4 Byte Länge, höchstens 4096 Blöcke.

Eine Datei ohne `b` und `bl`, aber mit `s` größer 0, konnte nicht gelesen werden (Grund in `w`). Sie darf nicht als leere Datei wiederhergestellt werden. Dasselbe gilt für einen Ordner, dessen Inhalt fehlt: Das steht in seinem `w` oder, wenn es sich erst später herausstellte, in `unreadFolders` der Version.

### Proxmox

Statt `manifest` steht `proxmox` mit den Dateien der Sicherung unter `archives`:

- `form: "fixed"` (Festplatte) und `"dynamic"` (Container, Format `pxar`): `lists` nennt Blocklisten; ihre Blöcke hintereinander ergeben die Datei. Eine Festplatte ist damit ein Rohabbild.
- `form: "blob"` (Konfiguration): `parts` hintereinander ergeben die Datei, wie der Proxmox-Client sie geschickt hat, mit 12 Byte Kopf. Beginnt dieser mit `42 AB 38 07 BE 83 70 A1`, folgt der Inhalt unverändert; bei `31 B9 58 42 6F B6 A3 7F` ist er mit Zstandard verpackt. Die letzten 4 Byte des Kopfs sind die CRC-32 des Rests.

## Ohne MatBu-Server lesen

Mit dem Image von MatBu, das Ziel wird nur gelesen:

```bash
docker run --rm -v /mnt/nas/backup:/ziel:ro ghcr.io/real-ttx/matbu repository ls /ziel
docker run --rm -v /mnt/nas/backup:/ziel:ro ghcr.io/real-ttx/matbu repository verify /ziel
docker run --rm -v /mnt/nas/backup:/ziel:ro -v /mnt/neu:/ausgabe ghcr.io/real-ttx/matbu \
  repository restore /ziel --version <Kennung> --to /ausgabe
```

`/mnt/nas/backup` ist der Ordner, in dem `MatBu` liegt. `--path` beschränkt die Wiederherstellung auf eine Datei oder einen Ordner. Die Festplatte einer VM kommt als Rohabbild heraus und lässt sich in Proxmox mit `qm importdisk <VM> drive-scsi0.img <Storage>` einbinden.

## Wenn etwas beschädigt ist

- **Index auf dem Server fehlt oder ist beschädigt:** nichts zu tun, MatBu baut ihn aus dem Ziel neu auf. Die Liste der absichtlich gelöschten Versionen übernimmt es aus dem beschädigten, wenn sie noch lesbar ist.
- **Blockdatei beschädigt oder weg:** Betroffen sind nur die Dateien, deren Blöcke darin lagen. Die nächste Sicherung schickt die Blöcke erneut, solange die Quelle sie noch hat, und die Version wird wieder vollständig.
- **Datei einer Version beschädigt:** MatBu schreibt sie aus der Kopie in seinem Index neu. Ohne diese Kopie ist nur diese Version verloren.
- **`repository.json` fehlt:** Sie enthält `{"format":"matbu-repository","formatVersion":1,"minReaderVersion":1,"id":"…","name":"…","createdUtc":"…","chunker":"fastcdc-1"}`. Die `id` steht als `repositoryId` in jeder Version.
