VisionPro Copilot (GitHub Copilot Edition) - interne Testversion / internal test build / 内部试用版
Build: {{BUILD}}

==============================================================================
DEUTSCH
==============================================================================
Voraussetzungen
  1. Windows 10/11 x64
  2. Cognex VisionPro installiert und lizenziert (entwickelt mit 9.6)
  3. .NET Framework 4.8 (in Windows 10/11 meist enthalten)
  4. GitHub Copilot CLI installiert und mit dem EIGENEN Konto angemeldet:
       copilot login
     Jede Nachricht verbraucht das Copilot-Kontingent dieses Kontos.

Start
  1. ZIP in einen lokalen Ordner entpacken (nicht direkt aus dem ZIP starten).
  2. VppEasyBuilder.exe starten.
  3. Unter "Modell" ein Modell wählen. Falls copilot.exe nicht gefunden wird,
     den Pfad dort angeben, z. B.
     %LOCALAPPDATA%\copilot-sdk\cli\<Version>\copilot.exe
  4. Eine .vpp-Datei laden und im Chat Fragen stellen. Nach jeder Antwort zeigt
     der Chat das verwendete Modell an.

Hinweise
  - Keine Cognex*.dll in diesen Ordner kopieren. Das Programm verwendet das
    lokal installierte VisionPro.
  - Der Chat kann vier Änderungen vorschlagen: Blob-Mindestfläche, fester
    Blob-Schwellenwert, PMAlign-Annahmeschwelle und Caliper-Kontrastschwelle.
    Sie werden erst nach Offline-Prüfung und Vergleich gespeichert und lassen
    sich rückgängig machen. Wirkt ein Parameter im aktuellen Modus des Tools
    nicht, wird der Vorschlag abgelehnt. Andere Änderungen erklärt der Chat nur.
  - Die erste Nachricht lädt das Projekt; danach antwortet der Chat schneller.
  - Prompts, VPP-Struktur und exportierte Bilder können über GitHub Copilot an
    ein Cloud-Modell gehen. Keine vertraulichen Kundendaten ohne Freigabe der
    Informationssicherheit verwenden.
  - Nur für den internen Gebrauch.
  - Bitte melden, wenn der Chat einen VisionPro-Parameter nicht findet oder eine
    falsche API nennt (Frage, Werkzeug, Antwort und angezeigtes Modell mitschicken).

Probleme an: {{CONTACT}}
  Bitte %LOCALAPPDATA%\VppCopilot\logs\error.log mitschicken.

==============================================================================
ENGLISH
==============================================================================
Requirements: Windows 10/11 x64; Cognex VisionPro installed and licensed
(built against 9.6); .NET Framework 4.8; GitHub Copilot CLI installed and
signed in with your OWN account (copilot login). Each message uses that
account's Copilot quota.

Start: extract the ZIP to a local folder, run VppEasyBuilder.exe, pick a model
under "Model" (set the copilot.exe path there if it is not found), load a .vpp
and chat. The chat shows which model answered after each reply.

Notes: never copy Cognex*.dll into this folder. The chat can propose four
changes: Blob minimum area, Blob hard threshold, PMAlign accept threshold and
Caliper contrast threshold. They are saved only after an offline trial and
comparison and can be undone; a change to a setting that has no effect in the
tool's current mode is refused. Other edits are explained only. The first
message loads the project; later replies are faster. Prompts, VPP structure
and images may reach a cloud model. Internal use only. Please report questions
where the chat cannot find a VisionPro setting or names a wrong API, with the
model shown. Contact: {{CONTACT}}. Log file: %LOCALAPPDATA%\VppCopilot\logs\error.log

==============================================================================
中文
==============================================================================
前提条件
  1. Windows 10/11 x64
  2. 已安装并授权 Cognex VisionPro（基于 9.6 开发）
  3. .NET Framework 4.8（Win10/11 一般自带）
  4. 已安装 GitHub Copilot CLI，并用自己的账号登录：copilot login
     每条消息都会消耗该账号的 Copilot 额度。

使用
  1. 把 ZIP 解压到本地文件夹（不要直接在 ZIP 里运行）。
  2. 运行 VppEasyBuilder.exe。
  3. 在“模型”里选择模型；如果找不到 copilot.exe，在那里填写路径，例如
     %LOCALAPPDATA%\copilot-sdk\cli\<版本>\copilot.exe
  4. 加载 .vpp 文件，在聊天框里提问。每次回答后会显示实际使用的模型。

注意
  - 不要把任何 Cognex*.dll 拷进这个文件夹，程序使用本机安装的 VisionPro。
  - 聊天可以提出四种修改：Blob 面积下限、Blob 固定阈值、PMAlign 接受阈值、
    Caliper 对比度阈值。要先离线试运行、对比后才会保存，并且可以撤销；
    参数在工具当前模式下不生效时，提案会被拒绝。其他修改聊天只给说明。
  - 第一条消息会加载工程，之后的回答更快。
  - 提示词、VPP 结构和导出的图像可能会经 GitHub Copilot 发到云端模型，
    未经信息安全部门批准，不要使用保密的客户数据。
  - 仅限内部使用。
  - 如果聊天找不到某个 VisionPro 参数，或者给出了错误的 API，请反馈（附上问题、工具、回答和显示的模型）。

问题反馈：{{CONTACT}}，请附上 %LOCALAPPDATA%\VppCopilot\logs\error.log
