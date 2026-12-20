# Audio Workshop

En Windows desktop audio editor bygget med WPF, C# og NAudio.

Vibe coded med ChatGPT Codex.

## Krav

- Windows 10 eller nyere
- .NET 10 SDK

## Start appen

```powershell
dotnet run --project AudioEditor.csproj
```

Vælg **File > Open** for at åbne en WAV-, MP3- eller FLAC-fil i sin egen fane. Under indlæsning vises fremdriften i en centreret popup. Luk en fane med krydset på fanen; ikke-gemte ændringer bliver du spurgt om. **File > Open recent** viser de seneste 10 åbnede filer, også efter genstart. **File > Save** gemmer ændringer over den aktive fil efter bekræftelse; **Save As** gemmer hele sporet til en ny fil.

Play, Pause og Stop er altid tilgængelige i bjælken nederst. Klik og træk på bølgeformen for at markere et udsnit. Scrollbaren under bølgeformen viser den synlige position og zoom; træk i den for at panorere. **File > Save selection as...** gemmer kun markeringen i WAV-, MP3- eller FLAC-format. Hold **Ctrl** nede og klik for at flytte den nærmeste ende af markeringen. Et almindeligt klik placerer playhead. Musehjulet zoomer omkring markøren. Højre- eller midterklik og træk for at panorere.

Stereo vises som to separate bølgeformer med venstre kanal øverst og højre kanal nederst.

Under **Edit** kan du fortryde og gentage lydændringer med **Undo**/**Redo** eller **Ctrl+Z**/**Ctrl+Y**. Historikken er separat for hvert åbent lydspor. Klip, slet, kopiér og indsæt med **Ctrl+X**, **Ctrl+K**, **Ctrl+C** og **Ctrl+V**. **Paste** erstatter markeringen; hvis intet er markeret, indsættes lyden ved playhead. Indsat lyd konverteres automatisk til målsporets sample rate og kanalantal.

Under **Effect > Normalize** kan du vælge målvolumen i procent (100 % som standard). Som standard normaliseres hver kanal separat; vælg **Normalize channels together** for at bevare kanalernes indbyrdes niveau. Bekræft med **Process**, eller afbryd med **Cancel**. En aktiv markering begrænser effekten til det markerede udsnit; ellers normaliseres hele lydsporet. Zoom og visningsposition bevares ved effekter samt undo/redo.

MP3-kodning bruger Windows Media Foundation; Windows N-udgaver kan kræve Media Feature Pack.
