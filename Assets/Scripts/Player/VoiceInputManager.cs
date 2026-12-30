using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;
using UnityEngine.Events;

namespace AeroMorphET
{
    /// <summary>
    /// Reconhecimento local por amostras para os comandos calibrados.
    ///
    /// Pipeline (tudo em quadros de ~20 ms, sem alocação de memória no loop):
    ///   microfone -> início da fala -> características do primeiro trecho -> SetForm()
    ///
    /// Por que é rápido:
    ///  - Lê só as amostras NOVAS do microfone, quadro a quadro (nada de reler/copiar janelas de 300 ms).
    ///  - Goertzel em 12 frequências por quadro (~4 mil multiplicações) no lugar da DFT O(N²) antiga.
    ///  - Classifica durante a fala; não espera o fim da palavra.
    ///  - Executa a ação diretamente, sem passar por strings/eventos no caminho crítico.
    ///
    /// Não é reconhecimento de fala: é comparação com amostras gravadas por você (calibração).
    /// O menu permite gravar cada comando. F1/F2/F3 continuam disponíveis para
    /// as três formas ao usar o modo de calibração no Editor.
    /// </summary>
    public sealed class VoiceInputManager : MonoBehaviour
    {
        public static VoiceInputManager Instance { get; private set; }

        public enum VoiceCommand
        {
            None = 0, Solid = 1, Liquid, Gas, NewGame, Pause, Continue, Restart,
            MainMenu, Left, Right, Jump, Slide, Options, Help, Back, Quit,
            Fullscreen, VolumeUp, VolumeDown, MuteMusic, UnmuteMusic
        }
        private const int CommandCount = (int)VoiceCommand.UnmuteMusic;

        [Serializable] public class StringEvent : UnityEvent<string> { }
        public StringEvent onRecognized = new StringEvent();
        public UnityEvent onListeningStarted = new UnityEvent();
        public UnityEvent onListeningStopped = new UnityEvent();

        [Header("Inicialização")]
        [SerializeField] private bool startListeningAutomatically = false;
        [SerializeField] private string microphoneDevice = "";
        [SerializeField] private int requestedSampleRate = 16000;

        [Header("Detecção de fala (VAD)")]
        [Tooltip("Volume mínimo (RMS) para considerar que começou a fala.")]
        [SerializeField, Range(0.002f, 0.1f)] private float voiceThreshold = 0.012f;
        [Tooltip("O limiar real = max(voiceThreshold, ruído de fundo * este valor).")]
        [SerializeField, Range(1.5f, 8f)] private float noiseMultiplier = 3f;
        [Tooltip("Silêncio necessário para aceitar a próxima palavra; não atrasa a primeira transformação.")]
        [SerializeField, Range(0.03f, 0.2f)] private float endSilenceSeconds = 0.08f;
        [Tooltip("Limite de captura para calibração e tentativa final; a decisão inicial usa só os primeiros 0,24 s.")]
        [SerializeField, Range(0.12f, 1.2f)] private float maxUtteranceSeconds = 0.65f;
        [Tooltip("Mínimo de quadros com voz para aceitar (filtra cliques/ruídos).")]
        [SerializeField, Range(2, 10)] private int minVoicedFrames = 3;
        [SerializeField, Range(0f, 0.5f)] private float cooldownSeconds = 0.1f;

        [Header("Classificador")]
        [Tooltip("Distância máxima aceita ao exemplo mais próximo (menor = mais rigoroso).")]
        [SerializeField, Range(0.3f, 3f)] private float maxDistance = 1.25f;
        [Tooltip("Diferença mínima entre 1ª e 2ª classe, em % (0 = sempre escolhe a mais próxima).")]
        [SerializeField, Range(0f, 0.5f)] private float minMargin = 0.1f;

        [Header("Calibração")]
        [SerializeField] private bool calibrationMode = false;
        [SerializeField] private bool saveCalibrationAutomatically = true;

        public bool IsListening { get; private set; }
        public bool IsCalibrating => calibrationMode;
        public bool HasVoiceSamples => HasAllTemplates();
        public bool HasCompleteCalibration
        {
            get
            {
                for (int i = 1; i <= CommandCount; i++)
                    if (templates[i].Count < RequiredSamplesPerCommand * 3) return false;
                return true;
            }
        }
        public static int CalibratableCommandCount => CommandCount;
        public static string GetCommandName(VoiceCommand command) => CommandName(command);
        public string LastRecognized { get; private set; } = "—";
        public float LastConfidence { get; private set; }
        public string Status { get; private set; } = "Parado";

        // ---------- constantes ----------
        private const string CalibrationFile = "aeromorph_voice_prefix_templates.json";
        private const int RequiredSamplesPerCommand = 5;
        private const int Bands = 12;                       // frequências Goertzel
        private const int FeatureDim = Bands * 2 + 2 + 1;   // 2 metades * bandas + 2 ZCR + 1 razão de energia
        private const float MinFreq = 250f, MaxFreq = 6500f;
        private const float FrameSeconds = 0.02f;
        private const float PrefixSeconds = 0.24f;
        private const float MinimumDecisionSeconds = 0.10f;
        private const int StableDecisions = 2;

        // ---------- microfone ----------
        private AudioClip clip;
        private int clipSamples;
        private int sampleRate;
        private int frameSize;
        private int readPos;
        private bool micReady;
        private float[] frameBuf;
        private float[] goertzelCoeff;

        // ---------- estado da captura ----------
        private bool capturing;
        private bool needSilence;
        private int frameCount;
        private int silentRun;
        private int voicedFrames;
        private int maxFrames;
        private int endSilenceFrames;
        private int prefixFrames;
        private int minimumDecisionFrames;
        private int rearmSilenceFrames;
        private VoiceCommand earlyCandidate;
        private int earlyCandidateCount;
        private float nextAllowedTime;
        private float noiseFloor;

        private float[] capBands;   // [maxFrames * Bands]
        private float[] capZcr;     // [maxFrames]
        private float[] capRms;     // [maxFrames]

        private readonly float[] curBands = new float[Bands];
        private float curZcr, curRms;

        private readonly float[] prevBands = new float[Bands];
        private float prevZcr, prevRms;
        private bool prevValid;

        private readonly float[] feature = new float[FeatureDim];

        // ---------- modelos ----------
        private readonly List<float[]>[] templates = CreateTemplateLists();
        private int calibrationTarget;
        private int calibrationCount;
        private int autoStopAtCount;
        private float autoCalibrationDeadline;

        private AlienMorphController morphController;

        [Serializable] private class Vec { public float[] v; }
        [Serializable] private class TemplateEntry { public int command; public List<Vec> vectors = new List<Vec>(); }
        [Serializable] private class TemplateSet { public List<TemplateEntry> entries = new List<TemplateEntry>(); }

        // =====================================================================
        private void Awake()
        {
            if (Instance != null && Instance != this) { Destroy(gameObject); return; }
            Instance = this;
            morphController = FindAnyObjectByType<AlienMorphController>();
            LoadTemplates();
        }

        private void Start()
        {
            if (startListeningAutomatically) StartListening();
        }

        public void StartListening()
        {
            if (IsListening) return;
#if UNITY_WEBGL
            SetStatus("Microfone local indisponível no WebGL");
            return;
#else
            try
            {
                string[] devices = Microphone.devices;
                if (devices == null || devices.Length == 0)
                {
                    SetStatus("Nenhum microfone encontrado");
                    UIManager.Instance?.SetVoiceFeedback("Nenhum microfone encontrado", false);
                    return;
                }

                if (string.IsNullOrWhiteSpace(microphoneDevice) || Array.IndexOf(devices, microphoneDevice) < 0)
                    microphoneDevice = devices[0];

                clip = Microphone.Start(microphoneDevice, true, 1, requestedSampleRate);
                if (clip == null) { SetStatus("Falha ao abrir microfone"); return; }

                sampleRate = clip.frequency;
                clipSamples = clip.samples;
                frameSize = ChooseFrameSize(clipSamples, sampleRate);
                frameBuf = new float[frameSize];

                float frameDur = (float)frameSize / sampleRate;
                maxFrames = Mathf.Clamp(Mathf.CeilToInt(maxUtteranceSeconds / frameDur) + 1, 6, 80);
                endSilenceFrames = Mathf.Max(1, Mathf.RoundToInt(endSilenceSeconds / frameDur));
                prefixFrames = Mathf.Min(maxFrames, Mathf.Max(2, Mathf.CeilToInt(PrefixSeconds / frameDur)));
                minimumDecisionFrames = Mathf.Min(prefixFrames, Mathf.Max(2, Mathf.CeilToInt(MinimumDecisionSeconds / frameDur)));
                capBands = new float[maxFrames * Bands];
                capZcr = new float[maxFrames];
                capRms = new float[maxFrames];

                BuildGoertzel();

                micReady = false;
                capturing = false;
                needSilence = false;
                rearmSilenceFrames = 0;
                prevValid = false;
                noiseFloor = 0f;
                IsListening = true;
                SetStatus(calibrationMode ? "Calibração: fale o comando selecionado" : "Aguardando voz...");
                UpdateUI();
                onListeningStarted?.Invoke();
            }
            catch (Exception ex)
            {
                IsListening = false;
                SetStatus("Erro no microfone: " + ex.Message);
                Debug.LogException(ex);
            }
#endif
        }

        public void StopListening()
        {
            if (!IsListening && clip == null) return;
            try
            {
#if !UNITY_WEBGL
                if (!string.IsNullOrEmpty(microphoneDevice) && Microphone.IsRecording(microphoneDevice))
                    Microphone.End(microphoneDevice);
#endif
            }
            catch (Exception ex) { Debug.LogWarning("Erro ao parar microfone: " + ex.Message); }

            clip = null;
            IsListening = false;
            capturing = false;
            micReady = false;
            SetStatus("Parado");
            UpdateUI();
            onListeningStopped?.Invoke();
        }

        // =====================================================================
        private void Update()
        {
#if !UNITY_WEBGL
            if (IsListening && clip != null) PumpMicrophone();
#endif
            if (calibrationMode && autoStopAtCount > 0 &&
                (calibrationCount >= autoStopAtCount || Time.unscaledTime >= autoCalibrationDeadline))
                StopCalibration();
            if (calibrationMode)
            {
                if (Input.GetKeyDown(KeyCode.F1)) BeginCalibration(VoiceCommand.Solid);
                else if (Input.GetKeyDown(KeyCode.F2)) BeginCalibration(VoiceCommand.Liquid);
                else if (Input.GetKeyDown(KeyCode.F3)) BeginCalibration(VoiceCommand.Gas);
                else if (Input.GetKeyDown(KeyCode.F4)) { calibrationTarget = 0; SetStatus("Calibração pausada"); }
            }
        }

#if !UNITY_WEBGL
        private void PumpMicrophone()
        {
            int pos = Microphone.GetPosition(microphoneDevice);
            if (pos < 0) return;

            if (!micReady)
            {
                if (pos <= 0) return;                       // microfone ainda iniciando
                readPos = (pos / frameSize) * frameSize;    // começa alinhado em um quadro
                micReady = true;
                return;
            }

            int available = pos - readPos;
            if (available < 0) available += clipSamples;

            // Se houve travada longa e estamos quase estourando o buffer circular, ressincroniza.
            if (available > clipSamples - frameSize * 2)
            {
                readPos = (pos / frameSize) * frameSize;
                available = 0;
                capturing = false;
                needSilence = true;
                rearmSilenceFrames = 0;
            }

            while (available >= frameSize)
            {
                clip.GetData(frameBuf, readPos); // nunca atravessa o fim do buffer (frameSize divide clipSamples)
                readPos += frameSize;
                if (readPos >= clipSamples) readPos = 0;
                available -= frameSize;
                ProcessFrame();
            }
        }
#endif

        // =====================================================================
        private void ProcessFrame()
        {
            ComputeFrame();

            float threshold = Mathf.Max(voiceThreshold, noiseFloor * noiseMultiplier);

            if (!capturing)
            {
                // Aprende o ruído de fundo só quando está quieto.
                if (curRms < threshold)
                    noiseFloor = noiseFloor <= 0f ? curRms : Mathf.Lerp(noiseFloor, curRms, 0.03f);

                if (needSilence)
                {
                    rearmSilenceFrames = curRms < threshold * 0.7f ? rearmSilenceFrames + 1 : 0;
                    if (rearmSilenceFrames >= endSilenceFrames) needSilence = false;
                    StorePrev();
                    return;
                }

                if (curRms >= threshold && Time.unscaledTime >= nextAllowedTime)
                {
                    capturing = true;
                    frameCount = 0;
                    silentRun = 0;
                    voicedFrames = 0;
                    earlyCandidate = VoiceCommand.None;
                    earlyCandidateCount = 0;
                    if (prevValid) AppendFrame(prevBands, prevZcr, prevRms); // 20 ms de pré-roll p/ consoantes suaves (l, g)
                    AppendFrame(curBands, curZcr, curRms);
                    voicedFrames++;
                    return;
                }

                StorePrev();
                return;
            }

            // --- capturando ---
            AppendFrame(curBands, curZcr, curRms);
            if (curRms >= threshold * 0.6f) { silentRun = 0; voicedFrames++; }
            else silentRun++;

            if (!calibrationMode && frameCount >= minimumDecisionFrames &&
                frameCount - silentRun >= minimumDecisionFrames &&
                frameCount <= prefixFrames && voicedFrames >= minVoicedFrames &&
                TryEarlyDecision())
            {
                capturing = false;
                needSilence = true;
                rearmSilenceFrames = 0;
                nextAllowedTime = Time.unscaledTime + cooldownSeconds;
                prevValid = false;
                return;
            }

            bool ended = silentRun >= endSilenceFrames;
            bool full = frameCount >= maxFrames;
            if (!ended && !full) return;

            capturing = false;
            needSilence = true;  // uma palavra completa não pode disparar outro comando pela sílaba seguinte
            rearmSilenceFrames = 0;
            nextAllowedTime = Time.unscaledTime + cooldownSeconds;
            prevValid = false;

            int usable = frameCount - silentRun;
            if (voicedFrames < minVoicedFrames || usable < minimumDecisionFrames) return;

            if (calibrationMode)
                CalibratePrefix(usable);
            else
            {
                BuildFeature(Mathf.Min(usable, prefixFrames));
                ClassifyOrCalibrate();
            }
        }

        private bool TryEarlyDecision()
        {
            if (HasCompleteCalibration) return false;
            if (!HasAllTemplates()) return false;

            BuildFeature(Mathf.Min(frameCount - silentRun, prefixFrames));
            VoiceCommand command;
            float confidence;
            if (!TryClassify(out command, out confidence))
            {
                earlyCandidate = VoiceCommand.None;
                earlyCandidateCount = 0;
                return false;
            }

            earlyCandidateCount = command == earlyCandidate ? earlyCandidateCount + 1 : 1;
            earlyCandidate = command;
            if (earlyCandidateCount < StableDecisions) return false;

            LastConfidence = confidence;
            ProcessRecognized(command);
            return true;
        }

        private void StorePrev()
        {
            Array.Copy(curBands, prevBands, Bands);
            prevZcr = curZcr;
            prevRms = curRms;
            prevValid = true;
        }

        private void AppendFrame(float[] bands, float zcr, float rms)
        {
            if (frameCount >= maxFrames) return;
            Array.Copy(bands, 0, capBands, frameCount * Bands, Bands);
            capZcr[frameCount] = zcr;
            capRms[frameCount] = rms;
            frameCount++;
        }

        // ---------- características do quadro ----------
        private void ComputeFrame()
        {
            float[] x = frameBuf;
            int n = frameSize;

            float sum = 0f;
            int zc = 0;
            float prev = x[0];
            for (int i = 0; i < n; i++)
            {
                float s = x[i];
                sum += s * s;
                if ((s >= 0f) != (prev >= 0f)) zc++;
                prev = s;
            }
            curRms = Mathf.Sqrt(sum / n);
            curZcr = (float)zc / n;

            float norm = 1f / ((float)n * n);
            for (int b = 0; b < Bands; b++)
            {
                float coeff = goertzelCoeff[b];
                float s1 = 0f, s2 = 0f;
                for (int i = 0; i < n; i++)
                {
                    float s0 = x[i] + coeff * s1 - s2;
                    s2 = s1;
                    s1 = s0;
                }
                float power = (s1 * s1 + s2 * s2 - coeff * s1 * s2) * norm;
                curBands[b] = Mathf.Log(power + 1e-10f);
            }
        }

        private void BuildGoertzel()
        {
            goertzelCoeff = new float[Bands];
            float maxF = Mathf.Min(MaxFreq, sampleRate * 0.45f);
            float ratio = Mathf.Pow(maxF / MinFreq, 1f / (Bands - 1));
            for (int b = 0; b < Bands; b++)
            {
                float f = MinFreq * Mathf.Pow(ratio, b);
                goertzelCoeff[b] = 2f * Mathf.Cos(2f * Mathf.PI * f / sampleRate);
            }
        }

        private static int ChooseFrameSize(int clipSamples, int rate)
        {
            int target = Mathf.Max(128, Mathf.RoundToInt(rate * FrameSeconds));
            for (int f = target; f >= target - 80 && f > 64; f--)
                if (clipSamples % f == 0) return f;
            for (int f = target + 1; f <= target + 80; f++)
                if (clipSamples % f == 0) return f;
            return target;
        }

        // ---------- vetor final da palavra ----------
        // 1ª metade (ataque: "l", "s", "g") + 2ª metade (vogal) + ZCR + contorno de energia.
        private void BuildFeature(int count)
        {
            int half = Mathf.Max(1, count / 2);
            int aStart = 0, aEnd = half;
            int bStart = count > 1 ? half : 0, bEnd = count;

            float zA, zB, eA, eB;
            HalfMean(aStart, aEnd, 0, out zA, out eA);
            HalfMean(bStart, bEnd, Bands, out zB, out eB);

            feature[Bands * 2] = zA * 4f;
            feature[Bands * 2 + 1] = zB * 4f;
            feature[Bands * 2 + 2] = Mathf.Clamp(Mathf.Log((eB + 1e-5f) / (eA + 1e-5f)), -2f, 2f) * 0.5f;
        }

        private void HalfMean(int start, int end, int offset, out float zcr, out float rms)
        {
            int n = Mathf.Max(1, end - start);
            for (int b = 0; b < Bands; b++) feature[offset + b] = 0f;
            float z = 0f, r = 0f;

            for (int f = start; f < end; f++)
            {
                int baseIdx = f * Bands;
                for (int b = 0; b < Bands; b++) feature[offset + b] += capBands[baseIdx + b];
                z += capZcr[f];
                r += capRms[f];
            }

            float mean = 0f;
            for (int b = 0; b < Bands; b++)
            {
                feature[offset + b] /= n;
                mean += feature[offset + b];
            }
            mean /= Bands;
            // Subtrair a média = invariância ao volume da voz.
            for (int b = 0; b < Bands; b++) feature[offset + b] = (feature[offset + b] - mean) * 0.25f;

            zcr = z / n;
            rms = r / n;
        }

        // ---------- classificação / calibração ----------
        private void ClassifyOrCalibrate()
        {
            if (!HasAllTemplates())
            {
                SetStatus("Amostras de voz indisponíveis");
                return;
            }

            VoiceCommand cmd;
            float conf;
            if (!TryClassify(out cmd, out conf))
            {
                LastConfidence = conf;
                SetStatus("Não reconhecido");
                return;
            }

            LastConfidence = conf;
            ProcessRecognized(cmd);
        }

        private void CalibratePrefix(int usableFrames)
        {
            if (calibrationTarget == 0 || usableFrames < minimumDecisionFrames) return;
            int limit = Mathf.Min(usableFrames, prefixFrames);
            AddPrefixTemplate(minimumDecisionFrames);
            AddPrefixTemplate(Mathf.Min(limit, (minimumDecisionFrames + prefixFrames) / 2));
            AddPrefixTemplate(limit);
            calibrationCount++;
            if (saveCalibrationAutomatically) SaveTemplates();

            string name = CommandName((VoiceCommand)calibrationTarget);
            SetStatus(calibrationCount >= RequiredSamplesPerCommand
                ? $"{name}: {calibrationCount} gravações (meta atingida)."
                : $"Gravação {calibrationCount}/{RequiredSamplesPerCommand}: {name}");
        }

        private void AddPrefixTemplate(int frames)
        {
            BuildFeature(frames);
            templates[calibrationTarget].Add((float[])feature.Clone());
        }

        private bool HasAllTemplates()
        {
            for (int i = 1; i <= (int)VoiceCommand.Gas; i++)
                if (templates[i].Count == 0) return false;
            return true;
        }

        private bool TryClassify(out VoiceCommand command, out float confidence)
        {
            command = VoiceCommand.None;
            confidence = 0f;
            float best = float.MaxValue, second = float.MaxValue;
            int bestClass = 0;

            for (int c = 1; c <= CommandCount; c++)
            {
                List<float[]> list = templates[c];
                if (list.Count == 0) continue;

                float classBest = float.MaxValue;
                for (int i = 0; i < list.Count; i++)
                {
                    float d = Distance(feature, list[i]);
                    if (d < classBest) classBest = d;
                }

                if (classBest < best) { second = best; best = classBest; bestClass = c; }
                else if (classBest < second) second = classBest;
            }

            if (bestClass == 0) return false;

            float margin = second < float.MaxValue ? (second - best) / Mathf.Max(1e-4f, second) : 1f;
            float absolute = Mathf.Clamp01(1f - best / maxDistance);
            confidence = 0.6f * absolute + 0.4f * Mathf.Clamp01(margin * 4f);

            if (best > maxDistance || margin < minMargin) return false;
            command = (VoiceCommand)bestClass;
            return true;
        }

        private static float Distance(float[] a, float[] b)
        {
            int n = Mathf.Min(a.Length, b.Length);
            float sum = 0f;
            for (int i = 0; i < n; i++)
            {
                float d = a[i] - b[i];
                sum += d * d;
            }
            return Mathf.Sqrt(sum / n);
        }

        // ---------- ação ----------
        private void ProcessRecognized(VoiceCommand command)
        {
            if (command <= VoiceCommand.Gas)
            {
                if (Time.timeScale <= 0f || GameManager.Instance?.IsGameOver == true) return;
                if (morphController == null) morphController = FindAnyObjectByType<AlienMorphController>();
                if (morphController == null) return;
                switch (command)
                {
                    case VoiceCommand.Solid: morphController.SetForm(AlienMorphController.MorphState.Solid); break;
                    case VoiceCommand.Liquid: morphController.SetForm(AlienMorphController.MorphState.Liquid); break;
                    case VoiceCommand.Gas: morphController.SetForm(AlienMorphController.MorphState.Gas); break;
                }
            }
            else GameVoiceCommands.Instance?.ExecuteCalibrated(CommandName(command));

            string name = CommandName(command);
            LastRecognized = name;
            onRecognized?.Invoke(name);
            UIManager.Instance?.SetVoiceFeedback("Comando: " + name, true);
            SetStatus("Comando executado: " + name);
        }

        /// <summary>Simula uma sílaba ou palavra completa (teclado/botão/teste).</summary>
        public void SimulateKeyword(string keyword)
        {
            if (string.IsNullOrWhiteSpace(keyword)) return;
            string k = keyword.Trim().ToLowerInvariant();
            switch (k)
            {
                case "so": case "só": case "solido": case "sólido": ProcessRecognized(VoiceCommand.Solid); break;
                case "li": case "liquido": case "líquido": ProcessRecognized(VoiceCommand.Liquid); break;
                case "ga": case "gas": case "gasoso": ProcessRecognized(VoiceCommand.Gas); break;
            }
        }

        // ---------- calibração ----------
        private void BeginCalibration(VoiceCommand command)
        {
            calibrationTarget = (int)command;
            calibrationCount = templates[calibrationTarget].Count / 3;
            string name = CommandName(command);
            SetStatus($"Fale '{name}' agora. Repita para adicionar amostras.");
            UIManager.Instance?.SetVoiceFeedback("Grave: " + name, true);
        }

        public void StartCalibration(VoiceCommand command)
        {
            StartCalibration(command, false);
        }

        public void StartCalibration(VoiceCommand command, bool finishAutomatically)
        {
            if (command < VoiceCommand.Solid || command > VoiceCommand.UnmuteMusic) return;
            GameVoiceCommands.Instance?.StopListening();
            if (!IsListening) StartListening();
            if (!IsListening)
            {
                GameVoiceCommands.Instance?.StartListening();
                return;
            }
            calibrationMode = true;
            capturing = false;
            needSilence = true;
            rearmSilenceFrames = 0;
            BeginCalibration(command);
            autoStopAtCount = finishAutomatically ? calibrationCount + RequiredSamplesPerCommand : 0;
            autoCalibrationDeadline = Time.unscaledTime + 35f;
        }

        public void StopCalibration()
        {
            if (!calibrationMode) return;
            calibrationMode = false;
            calibrationTarget = 0;
            autoStopAtCount = 0;
            SaveTemplates();
            SetStatus("Calibração salva. Aguardando voz...");
            StopListening();
            GameVoiceCommands.Instance?.StartListening();
        }

        public int GetCalibrationCount(VoiceCommand command)
        {
            int index = (int)command;
            return index >= 1 && index <= CommandCount ? templates[index].Count / 3 : 0;
        }

        public void ClearCalibration()
        {
            for (int i = 1; i <= CommandCount; i++) templates[i].Clear();
            calibrationCount = 0;
            SaveTemplates();
            SetStatus("Calibração apagada");
        }

        private void SaveTemplates()
        {
            try
            {
                var data = new TemplateSet();
                for (int c = 1; c <= CommandCount; c++)
                {
                    var entry = new TemplateEntry { command = c };
                    foreach (var v in templates[c]) entry.vectors.Add(new Vec { v = v });
                    data.entries.Add(entry);
                }
                File.WriteAllText(Path.Combine(Application.persistentDataPath, CalibrationFile),
                                  JsonUtility.ToJson(data), Encoding.UTF8);
            }
            catch (Exception ex) { Debug.LogWarning("Falha ao salvar calibração: " + ex.Message); }
        }

        private void LoadTemplates()
        {
            string personalPath = Path.Combine(Application.persistentDataPath, CalibrationFile);
            string bundledPath = Path.Combine(Application.streamingAssetsPath, CalibrationFile);
            if (!TryLoadTemplates(bundledPath))
                Debug.LogWarning("Metamorfose: amostras de voz não encontradas na build.");
            TryLoadTemplates(personalPath);
        }

        private bool TryLoadTemplates(string path)
        {
            if (!File.Exists(path)) return false;
            try
            {
                var data = JsonUtility.FromJson<TemplateSet>(File.ReadAllText(path, Encoding.UTF8));
                if (data?.entries == null) return false;
                var loaded = CreateTemplateLists();
                foreach (var entry in data.entries)
                {
                    if (entry.command < 1 || entry.command > CommandCount || entry.vectors == null) continue;
                    foreach (var vec in entry.vectors)
                    {
                        if (vec?.v == null || vec.v.Length != FeatureDim) continue;
                        bool valid = true;
                        for (int i = 0; i < FeatureDim; i++)
                            if (float.IsNaN(vec.v[i]) || float.IsInfinity(vec.v[i])) { valid = false; break; }
                        if (valid) loaded[entry.command].Add(vec.v);
                    }
                }
                for (int i = 1; i <= CommandCount; i++)
                {
                    if (loaded[i].Count > 0)
                    {
                        templates[i].Clear();
                        templates[i].AddRange(loaded[i]);
                    }
                }
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("Falha ao carregar calibração de " + path + ": " + ex.Message);
                return false;
            }
        }

        // ---------- utilidades ----------
        private static string CommandName(VoiceCommand command)
        {
            switch (command)
            {
                case VoiceCommand.Solid: return "sólido";
                case VoiceCommand.Liquid: return "líquido";
                case VoiceCommand.Gas: return "gasoso";
                case VoiceCommand.NewGame: return "novo jogo";
                case VoiceCommand.Pause: return "pausar";
                case VoiceCommand.Continue: return "continuar";
                case VoiceCommand.Restart: return "reiniciar";
                case VoiceCommand.MainMenu: return "menu principal";
                case VoiceCommand.Left: return "esquerda";
                case VoiceCommand.Right: return "direita";
                case VoiceCommand.Jump: return "pular";
                case VoiceCommand.Slide: return "abaixar";
                case VoiceCommand.Options: return "opções";
                case VoiceCommand.Help: return "ajuda";
                case VoiceCommand.Back: return "voltar";
                case VoiceCommand.Quit: return "sair";
                case VoiceCommand.Fullscreen: return "tela cheia";
                case VoiceCommand.VolumeUp: return "aumentar volume";
                case VoiceCommand.VolumeDown: return "diminuir volume";
                case VoiceCommand.MuteMusic: return "silenciar música";
                case VoiceCommand.UnmuteMusic: return "ativar música";
                default: return "—";
            }
        }

        private static List<float[]>[] CreateTemplateLists()
        {
            var result = new List<float[]>[CommandCount + 1];
            for (int i = 0; i < result.Length; i++) result[i] = new List<float[]>();
            return result;
        }

        private void SetStatus(string status) { Status = status; }
        private void UpdateUI() => UIManager.Instance?.SetMicrophoneState(IsListening);

        private void OnDestroy()
        {
            StopListening();
            if (Instance == this) Instance = null;
        }
    }
}
