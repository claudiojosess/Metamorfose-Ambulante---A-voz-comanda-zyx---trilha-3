using System;
using System.Collections.Generic;
using UnityEngine;
#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
using UnityEngine.Windows.Speech;
#endif

namespace AeroMorphET
{
    // Comandos completos para Windows. Criado automaticamente pelo sistema de menus
    // nas duas cenas; não depende de ligações manuais no Inspector.
    public sealed class GameVoiceCommands : MonoBehaviour
    {
        public static GameVoiceCommands Instance { get; private set; }
        public bool IsListening { get; private set; }
        public string Status { get; private set; } = "Iniciando comandos de voz...";

#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
        private KeywordRecognizer recognizer;
        private readonly Queue<string> pending = new Queue<string>();
        private readonly object pendingLock = new object();
        private float nextCommandTime;

        private static readonly string[] Keywords = {
            "novo jogo", "iniciar jogo", "jogar", "pausar", "pause", "continuar", "retomar",
            "reiniciar", "recomeçar", "menu principal", "esquerda", "direita", "pular",
            "saltar", "abaixar", "deslizar", "sólido", "líquido", "gasoso",
            "opções", "ajuda", "voltar", "sair", "tela cheia", "aumentar volume",
            "diminuir volume", "silenciar música", "ativar música", "calibrar voz",
            "salvar e voltar", "gravar sólido", "gravar líquido", "gravar gasoso",
            "gravar novo jogo", "gravar pausar", "gravar continuar", "gravar reiniciar",
            "gravar menu principal", "gravar esquerda", "gravar direita", "gravar pular",
            "gravar abaixar", "gravar opções", "gravar ajuda", "gravar voltar",
            "gravar sair", "gravar tela cheia", "gravar aumentar volume",
            "gravar diminuir volume", "gravar silenciar música", "gravar ativar música"
        };
#endif

        private void Awake()
        {
            if (Instance != null && Instance != this) { Destroy(this); return; }
            Instance = this;
        }

        private System.Collections.IEnumerator Start()
        {
            // Espera o Start do microfone local da cena para não disputar a entrada.
            yield return null;
            StartListening();
        }

        public void StartListening()
        {
            if (IsListening) return;
            var localVoice = VoiceInputManager.Instance;
            if (localVoice != null && localVoice.HasCompleteCalibration)
            {
                localVoice.StartListening();
                IsListening = localVoice.IsListening;
                Status = IsListening ? "Voz calibrada ativa" : localVoice.Status;
                return;
            }
#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
            try
            {
                VoiceInputManager.Instance?.StopListening();
                if (!PhraseRecognitionSystem.isSupported)
                {
                    Status = "Reconhecimento de fala indisponível neste Windows";
                    VoiceInputManager.Instance?.StartListening();
                    IsListening = VoiceInputManager.Instance?.IsListening == true;
                    return;
                }
                if (recognizer == null)
                {
                    recognizer = new KeywordRecognizer(Keywords, ConfidenceLevel.Medium);
                    recognizer.OnPhraseRecognized += OnPhraseRecognized;
                }
                recognizer.Start();
                IsListening = recognizer.IsRunning;
                Status = IsListening ? "Voz ativa: diga 'novo jogo'" :
                    "Não foi possível iniciar o reconhecimento de fala";
                if (!IsListening)
                {
                    VoiceInputManager.Instance?.StartListening();
                    IsListening = VoiceInputManager.Instance?.IsListening == true;
                }
            }
            catch (Exception ex)
            {
                Status = "Voz do Windows indisponível: " + ex.Message;
                Debug.LogWarning(Status);
                VoiceInputManager.Instance?.StartListening();
                IsListening = VoiceInputManager.Instance?.IsListening == true;
            }
#else
            Status = "Comandos completos por voz disponíveis no Windows";
            VoiceInputManager.Instance?.StartListening();
            IsListening = VoiceInputManager.Instance?.IsListening == true;
#endif
        }

        public void StopListening()
        {
#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
            if (recognizer != null && recognizer.IsRunning) recognizer.Stop();
            lock (pendingLock) pending.Clear();
#endif
            VoiceInputManager.Instance?.StopListening();
            IsListening = false;
            Status = "Voz desativada";
        }

#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
        private void OnPhraseRecognized(PhraseRecognizedEventArgs args)
        {
            lock (pendingLock) pending.Enqueue(args.text.ToLowerInvariant());
        }

        private void Update()
        {
            if (!IsListening) return;
            string command = null;
            lock (pendingLock)
            {
                if (pending.Count > 0) command = pending.Dequeue();
            }
            if (command == null || Time.unscaledTime < nextCommandTime) return;
            nextCommandTime = Time.unscaledTime + 0.25f;
            Execute(command);
        }
#endif

        public void ExecuteCalibrated(string command) => Execute(command);

        private void Execute(string command)
        {
            var menu = AeroMorphMenuSystem.EnsureInstance();
            var runner = FindFirstObjectByType<EndlessRunnerMovement>();
            bool executed = true;
            if (command.StartsWith("gravar ", StringComparison.Ordinal))
            {
                if (!AeroMorphMenuSystem.IsMenuVisible) return;
                string targetName = command.Substring(7);
                for (int i = 1; i <= VoiceInputManager.CalibratableCommandCount; i++)
                {
                    var target = (VoiceInputManager.VoiceCommand)i;
                    if (VoiceInputManager.GetCommandName(target) != targetName) continue;
                    menu.ShowVoiceCalibration();
                    VoiceInputManager.Instance?.StartCalibration(target, true);
                    return;
                }
                return;
            }
            switch (command)
            {
                case "novo jogo": case "iniciar jogo": case "jogar": menu.NewGame(); break;
                case "pausar": case "pause": menu.TogglePause(); break;
                case "continuar": case "retomar": menu.ContinueGame(); break;
                case "reiniciar": case "recomeçar": menu.RestartGame(); break;
                case "menu principal": menu.ReturnToMainMenu(); break;
                case "esquerda": runner?.MoveLeft(); break;
                case "direita": runner?.MoveRight(); break;
                case "pular": case "saltar": runner?.Jump(); break;
                case "abaixar": case "deslizar": runner?.Slide(); break;
                case "sólido": case "líquido": case "gasoso":
                    VoiceInputManager.Instance?.SimulateKeyword(command); break;
                case "opções": menu.ShowOptions(); break;
                case "ajuda": menu.ShowHelp(); break;
                case "voltar": menu.GoBack(); break;
                case "sair": if (AeroMorphMenuSystem.IsMenuVisible) menu.QuitGame(); break;
                case "tela cheia": menu.ToggleFullscreen(); break;
                case "aumentar volume": menu.SetMusicVolume(menu.MusicVolume + 0.1f); break;
                case "diminuir volume": menu.SetMusicVolume(menu.MusicVolume - 0.1f); break;
                case "silenciar música": menu.SetMusicVolume(0f); break;
                case "ativar música": menu.SetMusicVolume(0.85f); break;
                case "calibrar voz": menu.ShowVoiceCalibration(); break;
                case "salvar e voltar": menu.SaveVoiceCalibrationAndBack(); break;
                default: executed = false; break;
            }
            if (executed)
            {
                Status = "Comando: " + command;
                UIManager.Instance?.SetVoiceFeedback(Status, true);
            }
        }
        private void OnDestroy()
        {
            StopListening();
#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
            if (recognizer != null)
            {
                recognizer.OnPhraseRecognized -= OnPhraseRecognized;
                recognizer.Dispose();
                recognizer = null;
            }
#endif
            if (Instance == this) Instance = null;
        }
    }
}
