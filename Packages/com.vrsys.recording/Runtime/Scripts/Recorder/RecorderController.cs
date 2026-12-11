using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Unity.Netcode;
using Unity.XR.CoreUtils;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.SceneManagement;
using VRSYS.Core.Interaction;
using VRSYS.Core.Logging;
using VRSYS.Core.Networking;
using Random = UnityEngine.Random;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace VRSYS.Recording
{
    public enum RecordingUploadState
    {
        None,
        Uploading,
        Completed,
        Failed
    }

    [RequireComponent(typeof(RecorderState))]
    [RequireComponent(typeof(NetworkController))]
    public class RecorderController : MonoBehaviour
    {
        #region Native Plugin Bindings

        [DllImport("RecordingPlugin")]
        private static extern bool StopRecording(int recorderId);

        [DllImport("RecordingPlugin")]
        private static extern bool StopReplay(int recorderId);

        [DllImport("RecordingPlugin")]
        private static extern bool OpenExistingRecordingFile(int recorderId, string recordingDir,
            int recordingDirNameLength, string recordingName, int recordingNameLength);

        [DllImport("RecordingPlugin")]
        private static extern bool OpenExistingRecordingFileForEditing(int recorderId, string recordingDir,
            int recordingDirNameLength, string recordingName, int recordingNameLength);

        [DllImport("RecordingPlugin")]
        private static extern float GetRecordingDuration(int recorderId);

        [DllImport("RecordingPlugin")]
        private static extern bool CreateNewRecordingFile(int recorderId, string recordingDir,
            int recordingDirNameLength, string recordingName, int recordingNameLength);

        // Export endpoints take the path of a recording data file (.transform / .generic / .sound) and write
        // their output next to it. They return nothing, so success is checked via the output files.
        [DllImport("RecordingPlugin")]
        private static extern void ExportTransformDataToCSV(string transformFilePath, int transformFilePathLength);

        [DllImport("RecordingPlugin")]
        private static extern void ExportGenericDataToCSV(string genericFilePath, int genericFilePathLength);

        [DllImport("RecordingPlugin")]
        private static extern void ExportSoundDataToWAV(string soundFilePath, int soundFilePathLength);

        #endregion

        #region Serialized Fields & Runtime State

        public UnityEvent onReplayIsPreparing = new UnityEvent();
        public UnityEvent onReplayHasStarted = new UnityEvent();
        public UnityEvent onReplayHasEnded = new UnityEvent();
        public UnityEvent onRecordingHasStarted = new UnityEvent();
        public UnityEvent onRecordingHasEnded = new UnityEvent();

        // Raised in EndRecording before the native recording stops, while it is still open (e.g. for semantic events).
        public event Action RecordingStopping;

        // Raised for every recorder registered while a recording is prepared or running, not for replays.
        public event Action<Recorder> RecorderRegisteredForRecording;

        public int transformRecordingStepsPerSecond = 20;
        public int audioRecordingStepsPerSecond = 10;

        public bool attachTransformRecorderToAll = true;

        [Tooltip("Used when Attach Transform Recorder To All is off: only these objects and their children are " +
                 "recorded (transforms and, with Record All Sound Sources, their audio sources). A replay without a " +
                 "replay root drives only objects beneath them, so several recorders can record and replay different " +
                 "parts of the scene at the same time.")]
        public List<Transform> recordingRoots = new List<Transform>();
        public bool replayHierarchyChanges = true;
        public bool recordOnLocalTransformChangesOnly = true;
        public bool replayLocalTransformChangesOnly = true;
        public bool replayNetworkedTransformOnServerOnly = false;
        // The server spawns missing networked prefabs for the replay instead of every peer creating a local copy.
        public bool spawnNetworkedPrefabsForReplay = false;
        // How long a client waits for those spawned copies before it starts the replay without them.
        public float networkedSpawnTimeout = 5.0f;
        public bool playbackTransform = true;
        public bool instantiateMissingObjects = true;
        public bool recordMicro = true;
        public bool recordAudioListener = true;
        public bool recordAllSoundSources = true;

        [Tooltip("Skip audio blocks whose samples all stay within the silence threshold, so silent sources do not " +
                 "fill the .sound file. The first block of every source is always written, so the source still exists " +
                 "in the recording. Replay plays silence for the skipped blocks.")]
        public bool skipSilentAudio = true;

        [Tooltip("Largest absolute sample value that still counts as silence (1e-4 is about -80 dBFS).")]
        public float silenceThreshold = 1e-4f;

        // Replay options per kind of recorded sound. Audio is replayed when any of them is enabled (ReplayAudio).
        [Tooltip("Replay the recorded microphone (sound id 0).")]
        public bool replayMicrophone = true;

        [Tooltip("Replay the recorded audio listener mix (sound id 1) as a non-spatial source. It already contains " +
                 "every other sound, so it plays them twice when the sources are replayed too.")]
        public bool replayAudioListener = false;

        [Tooltip("Replay the recorded audio sources (sound ids 2 and up).")]
        public bool replayAudioSources = true;

        // True when any recorded sound is replayed.
        public bool ReplayAudio => replayMicrophone || replayAudioListener || replayAudioSources;

        [Tooltip("Optional anchor for playback. When set, recorded objects are matched/placed relative " +
                 "to this transform: pre-existing duplicate objects beneath it are matched to the " +
                 "recording, and objects that have to be instantiated for playback are created under it. " +
                 "Its position/rotation/scale thus offsets the whole replay. Leave empty to match/place " +
                 "objects at the scene root.")]
        public Transform replayRoot;

        public bool createWAV = false;
        public bool createCSV = false;
        public bool indefinitePlayback = false;
        public bool endPlaybackOnDurationReached = false;
        public bool synchronizedPlayback = false;
        public bool endPlaybackOnReplayError = false;
        public bool lateJoinPlayback = false;
        public bool downloadFilesFromServer = false;

        private ScenePreparator _scenePreparator;

        // Project folder the last recording was created in (see PrepareRecording).
        private string _activeRecordingDirectory;
        private string ActiveRecordingDirectory => string.IsNullOrEmpty(_activeRecordingDirectory)
            ? recorderState.ProjectDirectory
            : _activeRecordingDirectory;
        public RecorderState recorderState;
        public RecordingPluginSettings pluginSettings = new RecordingPluginSettings();
        private NetworkController _networkController;

        private float _lastTransformRecordTime;
        private float _lastReplayLoopTime;
        private const float ReclaimOnJumpSeconds = 0.5f;
        private double _recordingDspStartTime;

        // Use the audio clock for all recording tracks, including after a main-thread stall.
        internal float GetRecordingTime()
        {
            return (float)(AudioSettings.dspTime - _recordingDspStartTime);
        }
        private Dictionary<int, Recorder> _transformRecorder = new Dictionary<int, Recorder>();
        private Dictionary<int, Recorder> _audioRecorder = new Dictionary<int, Recorder>();
        private Dictionary<int, Recorder> _genericRecorder = new Dictionary<int, Recorder>();

        private float _lastReplayListRefresh;
        public bool localPlayback = false;
        private Coroutine _replayStartupRoutine;
        public bool uploadFilesToServer = false;
        public RecordingUploadState UploadState { get; private set; }
        private int _pendingRecordingUploads;
        private bool _recordingUploadFailed;
        // Kept for existing scene/prefab serialization; pluginSettings.logLevel controls all recording logs.
        [HideInInspector] public bool debugLogs = true;
        private const float ReplayBoundaryPaddingSeconds = 0.1f;
        private LogLevel _lastAppliedPluginLogLevel;
        private FramePerformance _recordingPerformance;
        private FramePerformance _playbackPerformance;

        private struct FramePerformance
        {
            private long _windowStarted;
            private long _totalTicks;
            private int _sampleCount;

            public double FrameMilliseconds { get; private set; }
            public double MaxFps { get; private set; }

            public void AddSample(long started)
            {
                long finished = Stopwatch.GetTimestamp();
                long elapsed = finished - started;
                FrameMilliseconds = elapsed * 1000.0 / Stopwatch.Frequency;
                if (_windowStarted == 0)
                    _windowStarted = started;

                _totalTicks += elapsed;
                _sampleCount++;
                if (finished - _windowStarted < Stopwatch.Frequency)
                    return;

                MaxFps = _totalTicks > 0 ? _sampleCount * (double)Stopwatch.Frequency / _totalTicks : 0.0;
                _windowStarted = finished;
                _totalTicks = 0;
                _sampleCount = 0;
            }
        }

        #endregion

        #region Logging

        private void DebugReplayStartupLog(string message)
        {
            if (!RecordingLogger.IsEnabled(LogLevel.Debug))
                return;

            RecordingLogger.LogDebug(GetType().Name, "[ReplayStartupDebug][frame=" + Time.frameCount +
                                                   "][time=" + Time.realtimeSinceStartup.ToString("F3") + "] " +
                                                   message, this);
        }

        #endregion

        #region Public Properties

        public double RecordingFrameMilliseconds => _recordingPerformance.FrameMilliseconds;
        public double PlaybackFrameMilliseconds => _playbackPerformance.FrameMilliseconds;
        public double RecordingMaxFps => _recordingPerformance.MaxFps;
        public double PlaybackMaxFps => _playbackPerformance.MaxFps;

        [HideInInspector]
        public int RecorderID
        {
            get
            {
                if (recorderState != null)
                    return recorderState.recorderID;

                return -1;
            }
        }

        [HideInInspector]
        public String FixedRecordingPlaybackFile
        {
            set
            {
                if (recorderState != null)
                    recorderState.fixedPlaybackRecordingName = value;
            }
            get
            {
                if (recorderState != null)
                    return recorderState.fixedPlaybackRecordingName;

                return "Empty";
            }
        }

        [HideInInspector]
        public Dictionary<string, GameObject> RecordedObjectPresent
        {
            get { return recorderState.recordedObjectPresent; }
        }

        [HideInInspector]
        public State CurrentState
        {
            get { return recorderState.currentState; }
        }

        public bool PlaybackIsPaused
        {
            get { return recorderState.replayPaused; }
        }

        #endregion

        #region Initialization

        public void Start()
        {
            recorderState = GetComponent<RecorderState>();
            _networkController = GetComponent<NetworkController>();
            _scenePreparator = GetComponent<ScenePreparator>();
            if (pluginSettings == null)
                pluginSettings = new RecordingPluginSettings();
            RecordingPluginConfigurator.ApplyInitialSettings(pluginSettings, recorderState.recorderID);
            _lastAppliedPluginLogLevel = pluginSettings.logLevel;

            if (recorderState.recordingDirectory == "")
                recorderState.recordingDirectory = Application.persistentDataPath + "/";

            // this is done to avoid potential interferences by corrupted states of the recording plugin
            bool resultStopRec = StopRecording(recorderState.recorderID);
            bool resultStopRep = StopReplay(recorderState.recorderID);
        }

        #endregion

        #region Generic Recorder Providers

        private readonly List<IGenericRecorderProvider>
            _genericRecorderProviders = new List<IGenericRecorderProvider>();

        /// <summary>
        /// Register an external provider (e.g. the optional Meta Avatar integration) that attaches
        /// additional <see cref="GenericRecorder"/>s when a recording or replay is prepared. This is
        /// the decoupled replacement for the previously hard-coded Meta avatar recorder attachment.
        /// </summary>
        public void RegisterGenericRecorderProvider(IGenericRecorderProvider provider)
        {
            if (provider != null && !_genericRecorderProviders.Contains(provider))
                _genericRecorderProviders.Add(provider);
        }

        public void UnregisterGenericRecorderProvider(IGenericRecorderProvider provider)
        {
            _genericRecorderProviders.Remove(provider);
        }

        private void AttachGenericRecorder()
        {
            foreach (IGenericRecorderProvider provider in _genericRecorderProviders)
            {
                if (provider != null)
                    provider.AttachGenericRecorders(this);
            }
        }

        #endregion

        #region Recorder Attachment

        public int GetNextAvailableSoundID()
        {
            for (int i = 0; i < 1000; ++i)
            {
                if (!_audioRecorder.ContainsKey(i))
                    return i;
            }

            return -1;
        }

        private unsafe void AttachSoundRecorder()
        {
            if (recorderState.currentState == State.Recording || recorderState.currentState == State.PrepareRecording)
            {
                if (RecordingLogger.IsEnabled(LogLevel.Info))
                    RecordingLogger.LogInfo(GetType().Name, "AttachSoundRecorder: recordMicro=" + recordMicro +
                                                           ", recordAudioListener=" + recordAudioListener +
                                                           ", recordAllSoundSources=" +
                                                           recordAllSoundSources + ", Microphone.devices=" +
                                                           Microphone.devices.Length +
                                                           ". (0 devices means no MicrophoneRecorder/id 0 is created.)",
                        this);

                if (Microphone.devices.Length > 0)
                {
                    if (recordMicro)
                    {
                        // Use the default Unity microphone device. Applications that capture audio through a
                        // specific voice SDK can inject their own clip via MicrophoneRecorder.SetMicrophoneReader.
                        string microphone = Microphone.devices[0];
                        if (RecordingLogger.IsEnabled(LogLevel.Info))
                            RecordingLogger.LogInfo(GetType().Name, "Default microphone: " + microphone, this);

                        GameObject newGo = new GameObject();
                        newGo.name = "SoundSource:0";
                        if (NetworkUser.LocalInstance != null)
                            newGo.transform.parent = NetworkUser.LocalInstance.transform;
                        else
                            newGo.transform.parent = transform;
                        MicrophoneRecorder microphoneRecorder = newGo.AddComponent<MicrophoneRecorder>();
                        microphoneRecorder.SetId(0);
                        microphoneRecorder.Controller = this;

                        // Only start a fresh Unity capture when nothing is already recording from this
                        // device. When a voice SDK such as ODIN already holds the microphone, calling
                        // Microphone.Start again would disrupt its active capture, so we skip it and leave
                        // the reader unset for the SDK-specific override (MicrophoneRecorder.SetMicrophoneReader).
                        if (!Microphone.IsRecording(microphone))
                        {
                            AudioClip microphoneClip =
                                Microphone.Start(microphone, true, 10, AudioSettings.outputSampleRate);
                            microphoneRecorder.SetMicrophoneReader(new MicrophoneClipReader(microphoneClip,
                                microphone));
                        }
                        else
                        {
                            if (RecordingLogger.IsEnabled(LogLevel.Info))
                                RecordingLogger.LogInfo(GetType().Name,
                                    "Microphone '" + microphone + "' is already recording (e.g. in use by a voice " +
                                    "SDK like ODIN); skipping Microphone.Start and leaving the reader for an override.",
                                    this);
                        }

                        if (NetworkUser.LocalInstance != null)
                            microphoneRecorder.SetUserTransform(NetworkUser.LocalInstance.head);

                        if (RecordingLogger.IsEnabled(LogLevel.Info))
                            RecordingLogger.LogInfo(GetType().Name,
                                "Created MicrophoneRecorder (id=0) on '" + newGo.name +
                                "'. Microphone.IsRecording(\"" + microphone + "\")=" +
                                Microphone.IsRecording(microphone) + ". If a voice SDK (ODIN) holds the mic, " +
                                "the reader must be overridden via MicrophoneRecorder.SetMicrophoneReader().", this);
                    }
                    // debug
                    // AudioSource testSource = newGo.AddComponent<AudioSource>();
                    // testSource.clip = microphoneClip;
                    // testSource.loop = true;
                    // testSource.Play();
                }

                if (recordAudioListener)
                {
                    var listener = FindAnyObjectByType<AudioListener>();
                    if (listener != null)
                    {
                        GameObject listenerGameObject = listener.gameObject;
                        GameObject newGo2 = new GameObject();
                        newGo2.name = "SoundSource:1";
                        newGo2.transform.parent = transform;
                        AudioListenerRecorder audioListenerRecorder = null;
                        if (recorderState.currentState == State.PreparingReplay ||
                            recorderState.currentState == State.Replaying)
                            audioListenerRecorder = newGo2.AddComponent<AudioListenerRecorder>();
                        else
                            audioListenerRecorder = listenerGameObject.AddComponent<AudioListenerRecorder>();
                        audioListenerRecorder.SetId(1);
                        audioListenerRecorder.Controller = this;
                    }
                }

                if (recordAllSoundSources)
                {
                    AudioSource[] sources =
                        FindObjectsByType<AudioSource>(FindObjectsInactive.Include, FindObjectsSortMode.None);
                    for (int i = 0; i < sources.Length; ++i)
                    {
                        if (!IsInRecordingScope(sources[i].gameObject))
                            continue;
                        AudioSourceRecorder recorder = sources[i].gameObject.AddComponent<AudioSourceRecorder>();
                        recorder.SetId(2 + i);
                        recorder.Controller = this;
                    }
                }
            }
        }


        private void AttachTransformRecorder()
        {
            if (RecordingLogger.IsEnabled(LogLevel.Info))
                RecordingLogger.LogInfo(GetType().Name,
                    "Attaching transform recorder scripts to gameobjects in the scene", this);

            // During replay with a configured replay root, only objects beneath that root are animated.
            // Attaching recorders to the replay-root subtree only prevents objects that share a recorded
            // hierarchy name but live outside the anchor (e.g. an original "/Cube" next to the anchored
            // duplicate "/Anchor/Cube") from being played back as well.
            if (recorderState.currentState == State.PreparingReplay && replayRoot != null)
            {
                AttachTransformRecorderRecursively(replayRoot.gameObject);
                if (RecordingLogger.IsEnabled(LogLevel.Info))
                    RecordingLogger.LogInfo(GetType().Name,
                        "Attaching transform recorder scripts to gameobjects in the scene finished", this);
                return;
            }

            if (!attachTransformRecorderToAll)
            {
                // Only the configured recording roots: recording captures them, and an in-place replay only drives them.
                foreach (Transform root in recordingRoots)
                    if (root != null)
                        AttachTransformRecorderRecursively(root.gameObject);
            }
            else
            {
                GameObject[] rootObjects = SceneManager.GetActiveScene().GetRootGameObjects();

                foreach (var rootObject in rootObjects)
                {
                    bool isRecordingSetup = rootObject.name.Contains("===RECORDING===");
                    //bool isScene = rootObject.name.Contains("__SCENE__");
                    bool isUi = rootObject.name.Contains("__UI__");
                    if (!isRecordingSetup /*&& !isScene*/ && !isUi)
                        AttachTransformRecorderRecursively(rootObject);
                }

                if (DontDestroySceneAccessor.Instance != null)
                {
                    rootObjects = DontDestroySceneAccessor.Instance.GetAllRootsOfDontDestroyOnLoad();

                    foreach (var rootObject in rootObjects)
                    {
                        bool isRecordingSetup = rootObject.name.Contains("===RECORDING===");
                        //bool isScene = rootObject.name.Contains("__SCENE__");
                        bool isUi = rootObject.name.Contains("__UI__");
                        if (!isRecordingSetup /*&& !isScene*/ && !isUi)
                            AttachTransformRecorderRecursively(rootObject);
                    }
                }
            }

            if (RecordingLogger.IsEnabled(LogLevel.Info))
                RecordingLogger.LogInfo(GetType().Name,
                    "Attaching transform recorder scripts to gameobjects in the scene finished", this);
        }

        public void AttachTransformRecorderRecursively(GameObject root)
        {
            if (recorderState.currentState == State.PreparingReplay)
            {
                if (root.GetComponent<NetworkUser>() != null)
                    return;
                if (root.GetComponent<XROrigin>() != null)
                    return;
            }

            // ExcludeFromRecording component (or the legacy "DoNotPlayback" tag): skip the object and its subtree.
            if (ExcludeFromRecording.IsMarked(root))
                return;


            foreach (Transform childTransform in root.transform)
            {
                AttachTransformRecorderRecursively(childTransform.gameObject);
            }


            TransformRecorder[] transformRecorders = root.GetComponents<TransformRecorder>();
            bool found = false;
            bool alreadyUsedForPlayback = false;
            foreach (var transformRecorder in transformRecorders)
            {
                if (transformRecorder.controller.RecorderID == RecorderID)
                    found = true;
                if (transformRecorder.controller.recorderState.currentState == State.Replaying ||
                    transformRecorder.controller.recorderState.currentState == State.PreparingReplay)
                    alreadyUsedForPlayback = true;
            }

            bool isReplayRoot = recorderState.currentState == State.PreparingReplay
                                && replayRoot != null && root.transform == replayRoot;

            bool attach = !found && !isReplayRoot &&
                          ((recorderState.currentState == State.PreparingReplay && !alreadyUsedForPlayback) ||
                           (recorderState.currentState == State.PrepareRecording ||
                            recorderState.currentState == State.Recording));
            if (attach)
            {
                TransformRecorder recorder = root.AddComponent<TransformRecorder>();
                recorder.controller = this;
                recorder.SetId(root.GetInstanceID());
                recorder.RegisterRecorder();
            }
        }

        #endregion

        #region Teardown

        private void CleanDestroy()
        {
            if (recorderState.currentState == State.Recording || recorderState.currentState == State.PrepareRecording)
            {
                EndRecording();
            }

            if (recorderState.currentState == State.Replaying ||
                recorderState.currentState == State.PreparingReplay)
            {
                GetComponent<IRecordingEditor>()?.CompletePendingEdits();
                bool result = StopReplay(recorderState.recorderID);
                OnReplayEnd();
                if (!result)
                    RecordingLogger.LogError(GetType().Name, "Could not stop the replay!", this);
                else
                    recorderState.currentState = State.Idle;
            }
        }

        private void OnDestroy()
        {
            CleanDestroy();
        }

        public void OnApplicationQuit()
        {
            CleanDestroy();
        }

        #endregion

        #region Recording & Replay Session Control

        public void PrepareAndStartDistributedReplay()
        {
            DebugReplayStartupLog("PrepareAndStartDistributedReplay called. state=" + recorderState.currentState +
                                  ", recorderId=" + recorderState.recorderID +
                                  ", selectedReplayFile=" + recorderState.selectedReplayFile +
                                  ", fixedPlaybackRecordingName=" + recorderState.fixedPlaybackRecordingName +
                                  ", recordingDirectory=" + recorderState.recordingDirectory +
                                  ", selectedServer=" + recorderState.selectedServer +
                                  ", downloadFilesFromServer=" + downloadFilesFromServer);
            if (recorderState.currentState == State.Idle)
            {
                _networkController.StartDownloadOnAllClientsEvent();
            }
            else
            {
                DebugReplayStartupLog("PrepareAndStartDistributedReplay ignored because state is " +
                                      recorderState.currentState + ".");
            }
        }

        public void StartLocalRecording()
        {
            recorderState.localRecording = true;
            PrepareRecording();
            StartRecording();
        }

        public void PrepareAndStartLocalReplay()
        {
            if (recorderState.currentState == State.Idle)
            {
                PrepareLocalReplay();
            }
        }

        public void PrepareLocalReplay()
        {
            if (RecordingLogger.IsEnabled(LogLevel.Info))
                RecordingLogger.LogInfo(GetType().Name, "Preparing local replay.", this);
            recorderState.currentState = State.PreparingReplay;
            localPlayback = true;
            if (downloadFilesFromServer)
                _networkController.StartDownloads();
        }

        public void StartReplay()
        {
            // Already waiting for networked replay copies (StartReplay is polled while preparing).
            if (_replayStartupRoutine != null)
                return;

            DebugReplayStartupLog("StartReplay entered. state=" + recorderState.currentState +
                                  ", recorderId=" + recorderState.recorderID +
                                  ", selectedReplayFile=" + recorderState.selectedReplayFile +
                                  ", fixedPlaybackRecordingName=" + recorderState.fixedPlaybackRecordingName +
                                  ", recordingDirectory=" + recorderState.recordingDirectory +
                                  ", localPlayback=" + localPlayback +
                                  ", replayRoot=" + (replayRoot == null ? "<null>" : replayRoot.name));
            recorderState.currentState = State.PreparingReplay;
            if (RecordingLogger.IsEnabled(LogLevel.Info))
                RecordingLogger.LogInfo(GetType().Name,
                    "Starting replay for recorder with id: " + recorderState.recorderID, this);

            bool openForEditing = GetComponent<IRecordingEditor>() != null;
            DebugReplayStartupLog("StartReplay before native open. openForEditing=" + openForEditing +
                                  ", recordingDirectoryLength=" + recorderState.recordingDirectory.Length +
                                  ", selectedReplayFileLength=" + recorderState.selectedReplayFile.Length);
            string replayDirectory = recorderState.ProjectDirectory;
            bool result = openForEditing
                ? OpenExistingRecordingFileForEditing(recorderState.recorderID, replayDirectory,
                    replayDirectory.Length, recorderState.selectedReplayFile,
                    recorderState.selectedReplayFile.Length)
                : OpenExistingRecordingFile(recorderState.recorderID, replayDirectory,
                    replayDirectory.Length, recorderState.selectedReplayFile,
                    recorderState.selectedReplayFile.Length);
            DebugReplayStartupLog("StartReplay after native open. result=" + result);

            if (!result)
            {
                RecordingLogger.LogError(GetType().Name, "Playback file existence check: Failed " + Time.time, this);
                return;
            }
            else
            {
                if (RecordingLogger.IsEnabled(LogLevel.Info))
                    RecordingLogger.LogInfo(GetType().Name, "Playback file existence check: Successful " + Time.time,
                        this);
            }

            DebugReplayStartupLog("StartReplay before GetRecordingDuration.");
            recorderState.recordingDuration = GetRecordingDuration(recorderState.recorderID);
            DebugReplayStartupLog("StartReplay after GetRecordingDuration. duration=" +
                                  recorderState.recordingDuration);
            recorderState.currentMinSliderValue = 0.0f;
            recorderState.currentMaxSliderValue = recorderState.recordingDuration;

            if (RecordingLogger.IsEnabled(LogLevel.Info))
                RecordingLogger.LogInfo(GetType().Name, "Preparing scene for playback.", this);
            DebugReplayStartupLog("StartReplay before PrepareReplayScene.");
            onReplayIsPreparing.Invoke();
            _scenePreparator.PrepareReplayScene();
            DebugReplayStartupLog("StartReplay after PrepareReplayScene.");

            // Networked prefabs spawned by the server arrive on clients through the network. Attach the recorders only
            // once they are all present, so they are matched like every other object.
            if (_scenePreparator.IsWaitingForNetworkedCopies)
            {
                _replayStartupRoutine = StartCoroutine(FinishReplayStartWhenCopiesPresent());
                return;
            }

            FinishReplayStart();
        }

        private IEnumerator FinishReplayStartWhenCopiesPresent()
        {
            DebugReplayStartupLog("StartReplay waiting for networked replay copies.");
            float deadline = Time.realtimeSinceStartup + networkedSpawnTimeout;
            while (_scenePreparator.IsWaitingForNetworkedCopies && Time.realtimeSinceStartup < deadline)
                yield return null;

            string missing = _scenePreparator.StopWaitingForNetworkedCopies();
            if (missing.Length > 0)
                RecordingLogger.LogWarning(GetType().Name,
                    "Networked replay objects did not arrive within " + networkedSpawnTimeout + " s, replaying without them: " + missing, this);

            _replayStartupRoutine = null;
            FinishReplayStart();
        }

        private void FinishReplayStart()
        {
            DebugReplayStartupLog("StartReplay before AttachTransformRecorder. playbackTransform=" + playbackTransform);
            if (playbackTransform)
            {
                AttachTransformRecorder();
                DebugReplayStartupLog("StartReplay after AttachTransformRecorder. transformRecorderCount=" +
                                      _transformRecorder.Count);
            }
            else
            {
                DebugReplayStartupLog("StartReplay skipped AttachTransformRecorder because playbackTransform=false.");
            }

            // Audio sources are already handeled by the scene preaparator prepare replay scene
            DebugReplayStartupLog("StartReplay before AttachGenericRecorder.");
            AttachGenericRecorder();
            DebugReplayStartupLog("StartReplay after AttachGenericRecorder. genericRecorderCount=" +
                                  _genericRecorder.Count);

            DebugReplayStartupLog("StartReplay before GetNamePresent.");
            recorderState.recordedObjectPresent = _scenePreparator.GetNamePresent();
            DebugReplayStartupLog("StartReplay after GetNamePresent. recordedObjectPresentCount=" +
                                  (recorderState.recordedObjectPresent == null
                                      ? 0
                                      : recorderState.recordedObjectPresent.Count));
            _playbackPerformance = default;
            recorderState.currentState = State.Replaying;
            recorderState.currentReplayTime = GetReplayStartTime();
            recorderState.currentRecordingTime = -1.0f;

            DebugReplayStartupLog("StartReplay before OnReplayStart.");
            OnReplayStart();
            DebugReplayStartupLog("StartReplay completed. state=" + recorderState.currentState +
                                  ", currentReplayTime=" + recorderState.currentReplayTime +
                                  ", recordingDuration=" + recorderState.recordingDuration);

            ReclaimReplayedNetworkObjects();
            onReplayHasStarted.Invoke();
        }

        // A client can own a networked prop the replay drives: it still owns it when the replay starts (ownership is
        // not returned after a grab), or it grabbed the prop during the replay. The server then has no authority and
        // skips it in the replay loop, and clients never replay networked transforms, so nobody would move it. The
        // server takes released props back at replay start, after a seek and when a rerecording take ends (called by
        // the editor), not on release: a thrown prop flies and lands under its owner's physics first. Props a client
        // holds, or a running take captures, stay with the client.
        public void ReclaimReplayedNetworkObjects()
        {
            if (!replayNetworkedTransformOnServerOnly || !_networkController.IsServerOrHost())
                return;

            foreach (var recorder in _transformRecorder.Values)
                ReclaimIfReleased(recorder);
        }

        private void ReclaimIfReleased(Recorder recorder)
        {
            if (recorder == null || !recorder.IsNetworkedRecorder() || recorder.HasNetworkAuthority() ||
                recorder.inRerecordingMode)
                return;

            InteractableNetworkState grabState = recorder.GetComponent<InteractableNetworkState>();
            if (grabState != null && grabState.IsSpawned && grabState.isGrabbed.Value)
            {
                // Let the owner release it if the grab flag outlived the grab; the prop then returns to the server.
                grabState.ReleaseIfNotHeld();
                return;
            }

            NetworkObject networkObject = recorder.GetComponentInParent<NetworkObject>();
            if (networkObject != null && networkObject.IsSpawned && !networkObject.IsOwnedByServer)
            {
                DebugReplayStartupLog("Reclaiming ownership of " + networkObject.name + " from client " +
                                      networkObject.OwnerClientId + " for replay.");
                networkObject.ChangeOwnership(NetworkManager.ServerClientId);
            }
        }

        /// <summary>Pauses the replay on this peer only (not networked).</summary>
        public void PlaybackPause()
        {
            if (recorderState != null)
                recorderState.replayPaused = true;
        }

        /// <summary>Resumes the replay on this peer only (not networked).</summary>
        public void PlaybackResume()
        {
            if (recorderState != null)
                recorderState.replayPaused = false;
        }

        /// <summary>Pauses the replay on all peers. Each peer then calls <see cref="PlaybackPause"/>.</summary>
        public void GlobalPlaybackPause()
        {
            GetNetworkController()?.TogglePlayPauseReplayOnAllClients(true);
        }

        /// <summary>Resumes the replay on all peers. Each peer then calls <see cref="PlaybackResume"/>.</summary>
        public void GlobalPlaybackResume()
        {
            GetNetworkController()?.TogglePlayPauseReplayOnAllClients(false);
        }

        private NetworkController GetNetworkController()
        {
            if (_networkController == null)
                _networkController = GetComponent<NetworkController>();
            return _networkController;
        }

        public void SendEndReplayEvent()
        {
            _networkController.EndReplayOnAllClientsEvent();
        }

        public void EndReplay()
        {
            if (_replayStartupRoutine != null)
            {
                StopCoroutine(_replayStartupRoutine);
                _replayStartupRoutine = null;
            }

            GetComponent<IRecordingEditor>()?.CompletePendingEdits();
            recorderState.currentState = State.Idle;
            if (RecordingLogger.IsEnabled(LogLevel.Info))
                RecordingLogger.LogInfo(GetType().Name,
                    "Stopping replay for recorder with id: " + recorderState.recorderID, this);
            bool result = StopReplay(recorderState.recorderID);

            if (result)
            {
                if (RecordingLogger.IsEnabled(LogLevel.Info))
                    RecordingLogger.LogInfo(GetType().Name, "Playback stopped successful! " + Time.time, this);
            }
            else
                RecordingLogger.LogError(GetType().Name, "Playback not stopped successful! " + Time.time, this);

            recorderState.ResetAfterReplay();
            OnReplayEnd();
            localPlayback = false;
            DestroyRecorder();
            onReplayHasEnded.Invoke();
            _scenePreparator.CleanReplayScene();
        }

        public void SendStartRecordingEvents()
        {
            _networkController.PrepareRecordingOnAllClientsEvent();

            _networkController.StartRecordingOnAllClientsEvent();
        }

        public void StartRecording()
        {
            if (_pendingRecordingUploads == 0)
                UploadState = RecordingUploadState.None;
            _recordingPerformance = default;
            _recordingDspStartTime = AudioSettings.dspTime;
            recorderState.currentState = State.Recording;
            recorderState.currentReplayTime = -1.0f;
            recorderState.currentRecordingTime = 0.0f;

            OnRecordingStart();
            if (RecordingLogger.IsEnabled(LogLevel.Info))
                RecordingLogger.LogInfo(GetType().Name,
                    "Starting recording for recorder with id: " + recorderState.recorderID, this);

            onRecordingHasStarted.Invoke();
        }

        public void PrepareRecording()
        {
            if (RecordingLogger.IsEnabled(LogLevel.Info))
                RecordingLogger.LogInfo(GetType().Name,
                    "Preparing recording for recorder with id: " + recorderState.recorderID, this);
            recorderState.currentState = State.PrepareRecording;

            AttachSoundRecorder();
            AttachTransformRecorder();
            AttachGenericRecorder();

            // Recorded into the project folder; uploads and exports after the recording use the same folder.
            _activeRecordingDirectory = recorderState.ProjectDirectory;
            Directory.CreateDirectory(_activeRecordingDirectory);
            bool result = CreateNewRecordingFile(recorderState.recorderID, _activeRecordingDirectory,
                _activeRecordingDirectory.Length, recorderState.recordingFile,
                recorderState.recordingFile.Length);
            if (!result)
                RecordingLogger.LogError(GetType().Name,
                    "Recording file creation: Failed for recorder with id: " + recorderState.recorderID, this);
            else if (RecordingLogger.IsEnabled(LogLevel.Info))
                RecordingLogger.LogInfo(GetType().Name,
                    "Recording file creation: Successful for recorder with id: " + recorderState.recorderID, this);
        }

        public void SendEndRecordingEvent()
        {
            _networkController.EndRecordingOnAllClientsEvent();
        }

        public void EndRecording()
        {
            RecordingStopping?.Invoke();

            recorderState.currentState = State.Idle;
            recorderState.localRecording = false;
            if (RecordingLogger.IsEnabled(LogLevel.Info))
                RecordingLogger.LogInfo(GetType().Name,
                    "Stopping recording for recorder with id: " + recorderState.recorderID, this);

            bool result = StopRecording(recorderState.recorderID);

            if (!result)
            {
                RecordingLogger.LogError(GetType().Name, "Recording stopped: Failed", this);
                return;
            }

            if (RecordingLogger.IsEnabled(LogLevel.Info))
                RecordingLogger.LogInfo(GetType().Name, "Recording stopped: Successful", this);

            if (uploadFilesToServer)
                UploadFilesToServer();

            if (createWAV)
            {
                if (RecordingLogger.IsEnabled(LogLevel.Info))
                    RecordingLogger.LogInfo(GetType().Name, "Started WAV file creation coroutine.", this);
                Invoke(nameof(WAVCreationCoroutine), 5.0f);
            }

            if (createCSV)
            {
                if (RecordingLogger.IsEnabled(LogLevel.Info))
                    RecordingLogger.LogInfo(GetType().Name, "Started CSV file creation coroutine.", this);
                Invoke(nameof(CSVCreationCoroutine), 5.0f);
            }

            OnRecordingEnd();

            _networkController.UpdateReplayList();

            DestroyRecorder();

            onRecordingHasEnded.Invoke();
        }

        #endregion

        #region Server Upload & File Export Triggers

        private void UploadFilesToServer()
        {
            string[] extensions = { ".transform", ".sound", ".recordmeta", ".generic", ".events" };
            extensions = extensions.Where(extension =>
                File.Exists(ActiveRecordingDirectory + recorderState.recordingFile + extension)).ToArray();
            if (_pendingRecordingUploads == 0)
                _recordingUploadFailed = false;
            if (extensions.Length == 0)
            {
                _recordingUploadFailed = true;
                UploadState = _pendingRecordingUploads > 0 ? RecordingUploadState.Uploading : RecordingUploadState.Failed;
                RecordingLogger.LogError(GetType().Name, "No recording files found to upload.", this);
                return;
            }

            // Count the whole batch before starting requests, including requests that fail immediately.
            _pendingRecordingUploads += extensions.Length;
            UploadState = RecordingUploadState.Uploading;
            string fileName = GenerateFileName();
            foreach (string extension in extensions)
                _networkController.Upload(recorderState.projectName,
                    ActiveRecordingDirectory + recorderState.recordingFile + extension,
                    fileName + extension, recorderState.selectedServer, OnRecordingFileUploaded);
        }

        private void OnRecordingFileUploaded(bool success)
        {
            _recordingUploadFailed |= !success;
            _pendingRecordingUploads--;
            if (_pendingRecordingUploads > 0)
                return;

            UploadState = _recordingUploadFailed ? RecordingUploadState.Failed : RecordingUploadState.Completed;
            if (UploadState == RecordingUploadState.Completed)
                RecordingLogger.LogInfo(GetType().Name, "Finished uploading all recording files.", this);
        }

        private string GenerateFileName()
        {
            string fileName = string.IsNullOrEmpty(recorderState.recordingFile)
                ? "Recording"
                : recorderState.recordingFile;

            switch (recorderState.fileNameDateSuffix)
            {
                case FileNameDateSuffix.None:
                    break;
                case FileNameDateSuffix.Date:
                    fileName += "_" + DateTime.Now.ToString("yyyyMMdd");
                    break;
                case FileNameDateSuffix.DateTime:
                    fileName += "_" + DateTime.Now.ToString("yyyyMMddHHmm");
                    break;
            }

            return fileName;
        }

        public void WAVCreationCoroutine()
        {
            StartCoroutine(CreateAndUploadWAVFiles());
        }

        public void CSVCreationCoroutine()
        {
            StartCoroutine(CreateCSVFile());
        }

        #endregion

        #region Recorder Registry

        public void RegisterRecorder(int id, Recorder recorder)
        {
            bool added = false;
            if (recorder is TransformRecorder && !_transformRecorder.ContainsKey(id))
            {
                _transformRecorder.Add(id, recorder);
                added = true;
            }
            if (recorder is AudioRecorder && !_audioRecorder.ContainsKey(id))
            {
                _audioRecorder.Add(id, recorder);
                added = true;
            }
            if (recorder is GenericRecorder && !_genericRecorder.ContainsKey(id))
            {
                _genericRecorder.Add(id, recorder);
                added = true;
            }

            // Only new recorders that take part in a recording, not those attached for a replay.
            bool forRecording = recorderState.currentState == State.PrepareRecording ||
                                recorderState.currentState == State.Recording;
            if (added && forRecording)
                RecorderRegisteredForRecording?.Invoke(recorder);
        }

        public void DeregisterRecorder(int id, Recorder recorder)
        {
            if (recorder is TransformRecorder && _transformRecorder.ContainsKey(id))
                _transformRecorder.Remove(id);
            if (recorder is AudioRecorder && _audioRecorder.ContainsKey(id))
                _audioRecorder.Remove(id);
            if (recorder is GenericRecorder && _genericRecorder.ContainsKey(id))
                _genericRecorder.Remove(id);
        }

        public Dictionary<int, Recorder> GetAudioRecorderDict()
        {
            return _audioRecorder;
        }

        public Dictionary<int, Recorder> GetTransformRecorderDict()
        {
            return _transformRecorder;
        }

        public Dictionary<int, Recorder> GetGenericRecorderDict()
        {
            return _genericRecorder;
        }

        public Recorder GetAudioRecorder(int id)
        {
            if (_audioRecorder.ContainsKey(id))
                return _audioRecorder[id];
            return null;
        }

        public Recorder GetGenericRecorder(int id)
        {
            if (_genericRecorder.ContainsKey(id))
                return _genericRecorder[id];
            return null;
        }

        public Recorder GetTransformRecorder(int id)
        {
            if (_transformRecorder.ContainsKey(id))
                return _transformRecorder[id];
            return null;
        }

        /// <summary>
        /// True if <paramref name="go"/> is within this recorder's recording scope: everything with Attach Transform
        /// Recorder To All, otherwise the recording roots and their children.
        /// </summary>
        public bool IsInRecordingScope(GameObject go)
        {
            if (go == null)
                return false;
            if (attachTransformRecorderToAll)
                return true;
            foreach (Transform root in recordingRoots)
                if (root != null && go.transform.IsChildOf(root))
                    return true;
            return false;
        }

        /// <summary>
        /// True if this recorder records or replays <paramref name="go"/> in its current state: during a replay with a
        /// replay root the objects beneath that root, otherwise the recording scope (see <see cref="IsInRecordingScope"/>).
        /// Test and generic-data components use it to find the recorder responsible for them when several recorders
        /// work on different parts of the scene.
        /// </summary>
        public bool CoversObject(GameObject go)
        {
            if (go == null || recorderState == null)
                return false;
            bool replay = recorderState.currentState == State.PreparingReplay ||
                          recorderState.currentState == State.Replaying;
            if (replay && replayRoot != null)
                return go.transform != replayRoot && go.transform.IsChildOf(replayRoot);
            return IsInRecordingScope(go);
        }

        public IEnumerator SignalObjectInstantiation(GameObject go)
        {
            if (recorderState.currentState == State.Recording && IsInRecordingScope(go) &&
                !ExcludeFromRecording.IsExcluded(go))
            {
                // This yield is done, as spawned network objects might be renamed briefly after spawn
                // Because of this the recorders are first attached after a small wait
                yield return new WaitForSeconds(0.3f);
                AttachTransformRecorderRecursively(go);
            }
        }

        private void DestroyRecorder()
        {
            foreach (var kv in _transformRecorder)
                if (kv.Value != null)
                    Destroy(kv.Value);

            foreach (var kv in _audioRecorder)
                if (kv.Value != null)
                    Destroy(kv.Value);

            foreach (var kv in _genericRecorder)
                if (kv.Value != null)
                    Destroy(kv.Value);

            _transformRecorder.Clear();
            _audioRecorder.Clear();
            _genericRecorder.Clear();
        }

        #endregion

        #region Replay Startup & Late-Join

        public void FixedUpdate()
        {
            if (recorderState.currentState == State.PreparingReplay)
            {
                if (!localPlayback)
                {
                    // Always report this peer's file status to the server, which waits for every peer before it
                    // starts the distributed replay. Files that already exist locally are not downloaded, so this
                    // also works without a file server when every peer has the recording on disk.
                    _networkController.UpdateDownloadStatusEvent();
                }
                else
                {
                    if ((downloadFilesFromServer && !_networkController.IsDownloading()) || !downloadFilesFromServer)
                        StartReplay();
                }
            }
        }

        private void SetFixedPlaybackRecordingFileIfSet()
        {
            if (recorderState.fixedPlaybackRecordingName != null &&
                recorderState.fixedPlaybackRecordingName.Length > 0 &&
                recorderState.selectedReplayFile != recorderState.fixedPlaybackRecordingName)
            {
                recorderState.selectedReplayFile = recorderState.fixedPlaybackRecordingName;
            }
        }

        private void LateJoinLocalPlaybackStart()
        {
            if (RecordingLogger.IsEnabled(LogLevel.Info))
                RecordingLogger.LogInfo(GetType().Name, "Trying to late join recording playback.", this);

            // make sure playback is started for late joining users
            if (recorderState.currentState == State.Idle && _networkController._userReplayTimes.Count > 0 &&
                !_networkController._userReplayTimes.ContainsKey(NetworkUser.LocalInstance.name))
                PrepareLocalReplay();

            if (recorderState.currentState == State.PreparingReplay && !localPlayback &&
                !_networkController.IsDownloading())
            {
                if (RecordingLogger.IsEnabled(LogLevel.Info))
                    RecordingLogger.LogInfo(GetType().Name,
                        "Late join local playback start. Downloads should be finished.", this);
                StartReplay();
            }
        }

        #endregion

        #region Recorder Lifecycle Callbacks

        private void OnRecordingStart()
        {
            foreach (var kv in _transformRecorder)
            {
                if (kv.Value != null)
                {
                    kv.Value.OnRecordingStart();
                }
            }

            foreach (var kv in _audioRecorder)
            {
                if (kv.Value != null)
                {
                    kv.Value.OnRecordingStart();
                }
            }

            foreach (var kv in _genericRecorder)
            {
                if (kv.Value != null)
                {
                    kv.Value.OnRecordingStart();
                }
            }
        }

        private void OnRecordingEnd()
        {
            if (RecordingLogger.IsEnabled(LogLevel.Info))
                RecordingLogger.LogInfo(GetType().Name, "OnRecordingEnd called!", this);
            foreach (var kv in _transformRecorder)
            {
                if (kv.Value != null)
                {
                    kv.Value.OnRecordingEnd();
                }
            }

            foreach (var kv in _audioRecorder)
            {
                if (kv.Value != null)
                {
                    kv.Value.OnRecordingEnd();
                }
            }

            foreach (var kv in _genericRecorder)
            {
                if (kv.Value != null)
                {
                    kv.Value.OnRecordingEnd();
                }
            }

            if (RecordingLogger.IsEnabled(LogLevel.Info))
                RecordingLogger.LogInfo(GetType().Name, "OnRecordingEnd finished!", this);
        }

        private void OnReplayStart()
        {
            if (RecordingLogger.IsEnabled(LogLevel.Info))
                RecordingLogger.LogInfo(GetType().Name, "OnReplayStart called!", this);
            foreach (var kv in _transformRecorder)
            {
                if (kv.Value != null)
                {
                    kv.Value.OnReplayStart();
                }
            }

            foreach (var kv in _audioRecorder)
            {
                if (kv.Value != null)
                {
                    kv.Value.OnReplayStart();
                }
            }

            foreach (var kv in _genericRecorder)
            {
                if (kv.Value != null)
                {
                    kv.Value.OnReplayStart();
                }
            }

            if (RecordingLogger.IsEnabled(LogLevel.Info))
                RecordingLogger.LogInfo(GetType().Name, "OnReplayStart finished!", this);
        }

        private void OnReplayEnd()
        {
            foreach (var kv in _transformRecorder)
            {
                if (kv.Value != null)
                {
                    kv.Value.OnReplayEnd();
                }
            }

            foreach (var kv in _audioRecorder)
            {
                if (kv.Value != null)
                {
                    kv.Value.OnReplayEnd();
                }
            }

            foreach (var kv in _genericRecorder)
            {
                if (kv.Value != null)
                {
                    kv.Value.OnReplayEnd();
                }
            }
        }

        #endregion

        #region Playback Synchronization

        private void SynchronizePlayback()
        {
            // make sure all users are close in time to each other in the playback
            // Note: this means that individual temporal navigation is not possible
            if (recorderState.currentState == State.Replaying && synchronizedPlayback)
            {
                float synchronisationMaxDeviation = 0.4f;
                // Synchronize every client to the host's (Netcode server's) replay time, broadcast via NetworkController.
                float serverPlaybackTime = _networkController.HostReplayTime;
                if (NetworkUser.LocalInstance == null)
                    return;

                if (Mathf.Abs(serverPlaybackTime - recorderState.currentReplayTime) > synchronisationMaxDeviation)
                {
                    float timeAdvance = 3.0f;
                    int it = 1;
                    int i = 0;
                    // Here we advance the playback time step by step to avoid potential crashes and freezes caused by large jumps in time
                    while (Mathf.Abs(serverPlaybackTime - recorderState.currentReplayTime) > timeAdvance & i < it)
                    {
                        i++;
                        if (RecordingLogger.IsEnabled(LogLevel.Info))
                            RecordingLogger.LogInfo(GetType().Name,
                                "Current playback time: " + recorderState.currentReplayTime + ", target time: " +
                                serverPlaybackTime, this);

                        if (recorderState.currentReplayTime < 1.0f)
                            recorderState.currentReplayTime = 1.0f;

                        foreach (var kv in _transformRecorder)
                        {
                            if (kv.Value != null)
                            {
                                bool playback = kv.Value.Replay(recorderState.currentReplayTime);

                                if (RecordingLogger.IsEnabled(LogLevel.Info))
                                    RecordingLogger.LogInfo(GetType().Name, "Playback state: " + playback, this);

                                if (recorderState.currentReplayTime + timeAdvance <
                                    recorderState.recordingDuration &&
                                    recorderState.currentReplayTime + timeAdvance < serverPlaybackTime)
                                {
                                    recorderState.currentReplayTime += timeAdvance;
                                }
                                else if (recorderState.currentReplayTime + timeAdvance >
                                         recorderState.recordingDuration &&
                                         serverPlaybackTime < recorderState.currentReplayTime)
                                {
                                    recorderState.currentReplayTime = 0.0f;
                                }

                                break;
                            }
                        }

                        foreach (var kv in _audioRecorder)
                        {
                            if (kv.Value != null && !kv.Value.Replay(recorderState.currentReplayTime))
                            {
                                break;
                            }
                        }

                        foreach (var kv in _genericRecorder)
                        {
                            if (kv.Value != null && !kv.Value.Replay(recorderState.currentReplayTime))
                            {
                                break;
                            }
                        }
                    }

                    if (RecordingLogger.IsEnabled(LogLevel.Info))
                        RecordingLogger.LogInfo(GetType().Name,
                            "Adjusting playback time from: " + recorderState.currentReplayTime + " to: " +
                            serverPlaybackTime, this);
                    recorderState.currentReplayTime = serverPlaybackTime;
                }
            }
        }

        #endregion

        #region Recording and Replay Frame Dispatch & State Handlers

        public void Update()
        {
            ApplyPluginLogLevelIfChanged();

            SetFixedPlaybackRecordingFileIfSet();

            if (recorderState.currentState != State.Recording && lateJoinPlayback)
                LateJoinLocalPlaybackStart();
        }

        private void ApplyPluginLogLevelIfChanged()
        {
            if (pluginSettings == null || pluginSettings.logLevel == _lastAppliedPluginLogLevel)
                return;

            RecordingPluginConfigurator.ApplyLogLevel(pluginSettings.logLevel);
            _lastAppliedPluginLogLevel = pluginSettings.logLevel;
        }

        private float GetReplayStartTime()
        {
            if (recorderState.recordingDuration <= ReplayBoundaryPaddingSeconds)
                return 0.0f;

            return ReplayBoundaryPaddingSeconds;
        }

        public void LateUpdate()
        {
            if (recorderState.currentState == State.Idle)
                Idle();

            if (recorderState.currentState == State.Recording)
            {
                long started = Stopwatch.GetTimestamp();
                try
                {
                    Recording();
                }
                finally
                {
                    _recordingPerformance.AddSample(started);
                }
            }

            if (recorderState.currentState == State.Replaying)
            {
                long started = Stopwatch.GetTimestamp();
                try
                {
                    AdvanceReplayTime();

                    // Sync after advancing, so host and client compare their replay times of this frame. Before
                    // advancing, a long client frame looked like the client falling behind and snapped it forward.
                    if (synchronizedPlayback)
                    {
                        // The host publishes its replay time; every client (incl. the host) syncs to it.
                        _networkController.PublishHostReplayTime(recorderState.currentReplayTime);
                        SynchronizePlayback();
                    }

                    if (recorderState.currentReplayTime < recorderState.recordingDuration - ReplayBoundaryPaddingSeconds ||
                        indefinitePlayback)
                        Replay();
                    else if (endPlaybackOnDurationReached)
                    {
                        if (!NetworkManager.Singleton)
                            EndReplay();
                        else
                            SendEndReplayEvent();
                    }
                }
                finally
                {
                    _playbackPerformance.AddSample(started);
                }
            }
        }

        // Default playback progression: replay time advances linearly while replaying and not paused,
        // independent of whether a TimeInteractor is present. The TimeInteractor (when used) adds its
        // own user-driven offset on top of this in Update().
        private void AdvanceReplayTime()
        {
            if (recorderState.replayPaused)
                return;

            // Replay time follows the real clock like the recording time (audio clock), not the frame rate:
            // unscaledDeltaTime is not capped by Time.maximumDeltaTime, so slow or stalled frames no longer slow
            // the replay down. Offline capture (Time.captureFramerate) keeps its fixed frame steps.
            float elapsed = Time.captureDeltaTime > 0.0f ? Time.deltaTime : Time.unscaledDeltaTime;

            // hold just short of the end (same as the old TimeInteractor behaviour) instead of
            // looping/auto-ending. Change the cap here if auto-end/loop is wanted.
            float nextPlaybackTime = recorderState.currentReplayTime + elapsed;
            bool nextTimeWithinDuration = nextPlaybackTime < recorderState.recordingDuration;

            if (nextTimeWithinDuration || indefinitePlayback)
                recorderState.currentReplayTime = nextPlaybackTime;
        }

        private void Idle()
        {
            if (Time.time - _lastReplayListRefresh >= 2.0f)
            {
                _networkController.UpdateReplayList();
                _lastReplayListRefresh = Time.time;
            }
        }

        private void Recording()
        {
            recorderState.currentRecordingTime = GetRecordingTime();
            if (Time.time - _lastTransformRecordTime > 1.0f / (float)transformRecordingStepsPerSecond)
            {
                try
                {
                    foreach (var kv in _transformRecorder)
                    {
                        if (kv.Value != null)
                        {
                            if (!kv.Value.Record(recorderState.currentRecordingTime))
                            {
                                EndRecording();
                                break;
                            }
                        }
                    }
                }
                catch (Exception e)
                {
                    RecordingLogger.LogError(GetType().Name, "Error while recording transforms: " + e, this);
                }

                try
                {
                    foreach (var kv in _audioRecorder)
                    {
                        if (kv.Value != null)
                        {
                            if (!kv.Value.Record(recorderState.currentRecordingTime))
                            {
                                EndRecording();
                                break;
                            }
                        }
                    }
                }
                catch (Exception e)
                {
                    RecordingLogger.LogError(GetType().Name, "Error while recording audio: " + e, this);
                }

                try
                {
                    foreach (var kv in _genericRecorder)
                    {
                        if (kv.Value != null)
                        {
                            if (!kv.Value.Record(recorderState.currentRecordingTime))
                            {
                                EndRecording();
                                break;
                            }
                        }
                    }
                }
                catch (Exception e)
                {
                    RecordingLogger.LogError(GetType().Name, "Error while recording arbitrary data: " + e, this);
                }

                _lastTransformRecordTime = Time.time;
            }

        }

        private void Replay()
        {
            // A seek (e.g. to review a take) puts released props back on their recorded path.
            if (Mathf.Abs(recorderState.currentReplayTime - _lastReplayLoopTime) > ReclaimOnJumpSeconds)
                ReclaimReplayedNetworkObjects();
            _lastReplayLoopTime = recorderState.currentReplayTime;

            foreach (var (k,v) in _transformRecorder)
            {
                if(v == null)
                    continue;
                
                // Networked transforms are replayed by the server only, and only while it sends their pose:
                // a prop a client holds is driven by that client and reaches everyone through the network.
                if (replayNetworkedTransformOnServerOnly && v.IsNetworkedRecorder() &&
                    (!_networkController.IsServerOrHost() || !v.HasNetworkAuthority()))
                {
                    // Networked objects are only spawned and despawned during a recording, so every peer follows
                    // their recorded visibility itself (Netcode does not sync whether an object is active).
                    if (!_networkController.IsServerOrHost())
                        (v as TransformRecorder)?.ReplayActiveState(recorderState.currentReplayTime);
                    continue;
                }
                
                bool res = v.Replay(recorderState.currentReplayTime);
                if (endPlaybackOnReplayError && !res)
                {
                    RecordingLogger.LogInfo(nameof(RecorderController), "Could not replay transform for object: " + v.gameObject.name);
                    SendEndReplayEvent();
                    return;
                }
            }

            foreach (var (k,v) in _audioRecorder)
            {
                if(v == null)
                    continue;
                bool res = v.Replay(recorderState.currentReplayTime);
                if (endPlaybackOnReplayError && !res)
                {
                    SendEndReplayEvent();
                    return;
                }
            }

            foreach (var (k,v) in _genericRecorder)
            {
                if(v == null)
                    continue;
                bool res = v.Replay(recorderState.currentReplayTime);
                if (endPlaybackOnReplayError && !res)
                {
                    SendEndReplayEvent();
                    return;
                }
            }

            if (recorderState.currentReplayTime > recorderState.recordingDuration && !indefinitePlayback)
                SendEndReplayEvent();
        }

        #endregion

        #region File Export Coroutines

        private string RecordingDataFilePath(string extension)
        {
            return Path.Combine(ActiveRecordingDirectory, recorderState.recordingFile + extension);
        }

        IEnumerator CreateAndUploadWAVFiles()
        {
            string soundFile = RecordingDataFilePath(".sound");
            if (!File.Exists(soundFile))
            {
                RecordingLogger.LogError(GetType().Name, "Could not create WAV files: no sound recording at " + soundFile, this);
                yield break;
            }

            DateTime exportStart = DateTime.Now.AddSeconds(-1);
            ExportSoundDataToWAV(soundFile, soundFile.Length);

            // The plugin writes one WAV file per recorded sound source: "<name>.sound_<sourceId>.wav".
            string soundFileName = Path.GetFileName(soundFile);
            string[] wavFiles = Directory.GetFiles(Path.GetDirectoryName(soundFile), soundFileName + "_*.wav")
                .Where(f => File.GetLastWriteTime(f) >= exportStart)
                .OrderBy(f => f)
                .ToArray();

            if (wavFiles.Length == 0)
            {
                RecordingLogger.LogError(GetType().Name, "Could not create WAV files!", this);
                yield break;
            }

            if (RecordingLogger.IsEnabled(LogLevel.Info))
                RecordingLogger.LogInfo(GetType().Name, "Created " + wavFiles.Length + " WAV file(s) from " + soundFile, this);

            string date = DateTime.Now.ToString("g", CultureInfo.GetCultureInfo("es-ES")).Replace(" ", "_")
                .Replace(":", "_").Replace("/", "_");

            foreach (string audioFile in wavFiles)
            {
                // "<name>.sound_<sourceId>.wav" -> "<sourceId>"
                string sourceId = Path.GetFileNameWithoutExtension(audioFile).Substring(soundFileName.Length + 1);
                if (RecordingLogger.IsEnabled(LogLevel.Info))
                    RecordingLogger.LogInfo(GetType().Name, "Trying to transmit audio file: " + audioFile, this);
                _networkController.Upload(recorderState.projectName, audioFile,
                    recorderState.recordingFile + "_" + date + "_" + sourceId + ".wav",
                    recorderState.selectedServer);
            }

            yield return null;
        }

        IEnumerator CreateCSVFile()
        {
            // Both CSV exports write "<name>.csv" (and append to an existing file), so each result is
            // renamed right away: "<name>_transform.csv" and "<name>_generic.csv".
            bool anyCreated = false;
            anyCreated |= ExportToCSV(".transform", "_transform.csv",
                path => ExportTransformDataToCSV(path, path.Length));
            anyCreated |= ExportToCSV(".generic", "_generic.csv",
                path => ExportGenericDataToCSV(path, path.Length));

            if (!anyCreated)
                RecordingLogger.LogError(GetType().Name, "Could not create CSV file!", this);
            yield return null;
        }

        private bool ExportToCSV(string dataExtension, string targetSuffix, Action<string> export)
        {
            string dataFile = RecordingDataFilePath(dataExtension);
            if (!File.Exists(dataFile))
            {
                if (RecordingLogger.IsEnabled(LogLevel.Info))
                    RecordingLogger.LogInfo(GetType().Name, "No " + dataExtension + " recording to export at " + dataFile, this);
                return false;
            }

            string pluginOutput = RecordingDataFilePath(".csv");
            string target = Path.Combine(ActiveRecordingDirectory, recorderState.recordingFile + targetSuffix);

            if (File.Exists(pluginOutput))
                File.Delete(pluginOutput); // the plugin appends, so start from an empty file

            export(dataFile);

            if (!File.Exists(pluginOutput))
            {
                RecordingLogger.LogError(GetType().Name, "CSV export produced no file for " + dataFile, this);
                return false;
            }

            if (File.Exists(target))
                File.Delete(target);
            File.Move(pluginOutput, target);

            if (RecordingLogger.IsEnabled(LogLevel.Info))
                RecordingLogger.LogInfo(GetType().Name, "Created CSV file: " + target, this);
            return true;
        }

        #endregion

        #region Object Id Mapping & Accessors

        public void AddOriginalIdGameobject(int originalId, int newId, GameObject go)
        {
            if (!recorderState.originalIdGameObjects.ContainsKey(originalId))
            {
                recorderState.originalIdGameObjects.Add(originalId, go);
                if (!recorderState.newIdOriginalId.ContainsKey(newId))
                    recorderState.newIdOriginalId.Add(newId, originalId);
            }
        }

        public float GetRecordingDuration()
        {
            return recorderState.recordingDuration;
        }

        #endregion
    }
}
