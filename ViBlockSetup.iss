; Script do Inno Setup para gerar o instalador profissional Instalador_ViBlockPC.exe
; Antes de compilar este script, rode no terminal do VS Code:
; dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o .\Publicacao

#define MyAppName "ViBlock PC"
#define MyAppVersion "1.0"
#define MyAppPublisher "ViBlock"
#define MyAppExeName "ViBlockPC.exe"

[Setup]
AppId={{8F4E9A12-3C7D-4B21-9E5A-2D1F7A8C9011}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
OutputDir=.\InstaladorPronto
OutputBaseFilename=Instalador_ViBlockPC
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
PrivilegesRequired=lowest

[Languages]
Name: "brazilianportuguese"; MessagesFile: "compiler:Languages\BrazilianPortuguese.isl"

[Tasks]
Name: "desktopicon"; Description: "Criar atalho na Área de Trabalho"; GroupDescription: "Atalhos:"; Flags: unchecked
Name: "autostart"; Description: "Iniciar o ViBlock PC em segundo plano junto com o Windows"; GroupDescription: "Inicialização:"

[Files]
Source: ".\Publicacao\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "ViBlockPC"; ValueData: """{app}\{#MyAppExeName}"" --background"; Flags: uninsdeletevalue; Tasks: autostart

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "Abrir o {#MyAppName} agora"; Flags: nowait postinstall skipifsilent
