# Metamorfose Ambulante: A voz comanda Zyx — Trilha 3

Jogo 3D do gênero endless runner desenvolvido em Unity. Zyx corre por três pistas, desvia de obstáculos e alterna entre as formas sólida, líquida e gasosa.

O jogo começou como projeto em equipe na Trilha 2. Na Trilha 3, Claudio Jose dos Santos Silva ampliou individualmente os comandos de voz: além das transformações, a voz aciona movimento, pulo, abaixar, partida, pausa, menus e opções. Os controles por teclado continuam disponíveis.

## Abrir o projeto

1. Abra esta pasta no Unity Hub com **Unity 6000.6.0f1**.
2. Abra `Assets/Scenes/MenuPrincipal.unity` ou `Assets/Scenes/Main.unity`.
3. Pressione Play e inicie uma partida.

Para usar as frases completas por voz, execute no Windows com um microfone e suporte ao reconhecimento de fala do sistema. `GameVoiceCommands.cs` usa `KeywordRecognizer`. `VoiceInputManager.cs` oferece calibração local dos comandos.

## Controles

| Ação | Voz | Teclado |
| --- | --- | --- |
| Mudar de pista | “esquerda”, “direita” | A/D ou setas esquerda/direita |
| Pular | “pular” | Espaço ou seta para cima |
| Abaixar | “abaixar” | S ou seta para baixo |
| Mudar de forma | “sólido”, “líquido”, “gasoso” | 1, 2, 3 |
| Partida e menus | “novo jogo”, “pausar”, “continuar”, “reiniciar”, “opções”, “ajuda”, “voltar” | Botões do menu e Esc para pausa |

Os comandos de voz também incluem ajustes de volume, música e tela cheia. O menu mostra o estado do microfone.

## Arquivos principais

- `Assets/Scripts/Player/GameVoiceCommands.cs`: reconhece as frases e encaminha as ações.
- `Assets/Scripts/Player/VoiceInputManager.cs`: captura e calibração local da voz.
- `Assets/Scripts/Player/EndlessRunnerMovement.cs`: movimentação, pulo e abaixar.
- `Assets/Scripts/UI/AeroMorphMenuSystem.cs`: partida, pausa, menus e opções.

As pastas geradas pelo Unity e a build executável não fazem parte do código-fonte versionado. Gere e teste uma nova build Windows a partir desta versão do projeto antes de distribuí-la.
