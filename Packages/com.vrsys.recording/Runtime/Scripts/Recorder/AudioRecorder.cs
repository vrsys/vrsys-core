using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using UnityEngine;
using VRSYS.Core.Logging;

namespace VRSYS.Recording
{
    public class AudioRecorder : Recorder
    {
        
        [DllImport("RecordingPlugin")]
        protected static extern bool RecordSoundDataAtTimestamp(int recorderId, float[] soundData, int soundDataLength,
            int samplingRate, int startIndex, int channelNum, float timeStamp, int soundOrigin);

        [DllImport("RecordingPlugin")]
        protected static extern bool RecordSoundDataWithGOInfoAtTimestamp(int recorderId, float[] soundData,
            int soundDataLength,
            int samplingRate, int startIndex, int channelNum, int correspondingGOID, float timeStamp, int soundOrigin);

        [DllImport("RecordingPlugin")]
        private static extern int GetSoundChunkForTime(int recorderId, int soundOrigin, float timeStamp,
            IntPtr soundData);

        [DllImport("RecordingPlugin")]
        private static extern int GetSoundChunkAndGOInformationForTime(int recorderId, int soundOrigin, float timeStamp,
            IntPtr soundData, IntPtr correspondingGOID);

        [DllImport("RecordingPlugin")]
        private static extern int GetSamplingRate(int recorderId, int soundOrigin);

        [DllImport("RecordingPlugin")]
        private static extern int GetChannelNum(int recorderId, int soundOrigin);
        [DllImport("RecordingPlugin")]
        private static extern float GetSoundStartTime(int recorderId, int soundOrigin);
        
        public struct RerecordChunk
        {
            public float time;
            public float[] samples;
            public int samplingRate;
            public int channelNum;
            public int correspondingGameobjectId;
        }

        public GameObject correspondingGameObject;

        [Tooltip("Spatial blend of the AudioSource that replays this sound (1 = 3D at the recorded emitter, 0 = 2D).")]
        public float replaySpatialBlend = 1f;

        // Silence detection while recording. Only touched by the thread that records this source (the audio
        // thread for AudioSource and AudioListener recorders, the main thread for the microphone).
        private bool _wroteFirstChunk;
        private int _recordedChunks;
        private int _skippedSilentChunks;

        private List<RerecordChunk> _rerecBuffer = new List<RerecordChunk>();
        private readonly object _rerecSync = new object();

        private readonly object _pendingSync = new object();
        private List<float[]> _pendingChunks = new List<float[]>();
        private List<int> _pendingChannels = new List<int>();
        private List<float> _pendingTimes = new List<float>();
        private double _captureDspStart;
        private float _captureReplayStart;
        protected int _rerecCorrespondingGoId;

        public override void BeginRerecordCapture()
        {
            lock (_rerecSync)
                _rerecBuffer.Clear();
            lock (_pendingSync)
            {
                _pendingChunks.Clear();
                _pendingChannels.Clear();
                _pendingTimes.Clear();
            }
            _captureDspStart = AudioSettings.dspTime;
            _captureReplayStart = controller.recorderState.currentReplayTime;

            GameObject go = correspondingGameObject != null ? correspondingGameObject : gameObject;
            _rerecCorrespondingGoId = controller.recorderState.ResolveOriginalId(go);
            base.BeginRerecordCapture();
            SuspendPlayback();
        }

        protected void EmitRerecordChunk(RerecordChunk chunk)
        {
            lock (_rerecSync)
                _rerecBuffer.Add(chunk);
        }

        protected void QueueRerecordRawChunk(float[] data, int channels)
        {
            if (!inRerecordingMode || data == null || channels <= 0)
                return;
            float[] copy = new float[data.Length];
            Array.Copy(data, copy, data.Length);
            lock (_pendingSync)
            {
                _pendingChunks.Add(copy);
                _pendingChannels.Add(channels);
                _pendingTimes.Add(_captureReplayStart + (float)(AudioSettings.dspTime - _captureDspStart));
            }
        }

        protected void DrainPendingChunksToRerecBuffer(float currentReplayTime, int samplingRate)
        {
            List<float[]> chunks;
            List<int> channels;
            List<float> times;
            lock (_pendingSync)
            {
                if (_pendingChunks.Count == 0)
                    return;
                chunks = _pendingChunks;
                channels = _pendingChannels;
                times = _pendingTimes;
                _pendingChunks = new List<float[]>();
                _pendingChannels = new List<int>();
                _pendingTimes = new List<float>();
            }

            for (int i = 0; i < chunks.Count; ++i)
            {
                float[] samples = chunks[i];
                int ch = Mathf.Max(1, channels[i]);
                EmitRerecordChunk(new RerecordChunk
                {
                    time = times[i],
                    samples = samples,
                    samplingRate = samplingRate,
                    channelNum = ch,
                    correspondingGameobjectId = _rerecCorrespondingGoId
                });
            }
        }

        public List<RerecordChunk> DrainRerecordChunks()
        {
            lock (_rerecSync)
            {
                List<RerecordChunk> drained = _rerecBuffer;
                _rerecBuffer = new List<RerecordChunk>();
                return drained;
            }
        }

        private AudioClip _clip;
        private AudioSource _source;
        private float globalRecordingStartOffset = 0.0f;

        protected int RecordingSamplingRate = -1;
        protected int RecordingChannelNum = -1;
        protected int SoundRecordingStepsPerSecond = 10;
        protected float RecordingTime = -1.0f;
        protected bool FirstRecord = false;

        private int _playbackSamplingRate = -1;
        private int _playbackChannelNum = -1;
        
        private float[][] _replayAudioData =
        {
            new float[1000],
            new float[512],
            new float[1024],
            new float[2048],
            new float[4096],
            new float[4800]
        };
        private bool _initializedReplay = false;
        private float _nextSoundReplayTime;
        private int _audioWritePos;
        private float[] _soundDTO = new float[4800];
        protected int[] _goIDDTO = new int[1];
        private float[] _emptySound = new float[1024];

        private GameObject _audioSourceGo;
        private GameObject _targetGo;

        public struct PlaybackAudioInfo
        {
            public int samplingRate, channels, originalGameObjectId;
        }

        // Query the actual recorded emitter, not this replay object's runtime instance ID.
        public unsafe bool TryGetPlaybackAudioInfo(float time, out PlaybackAudioInfo info)
        {
            info = new PlaybackAudioInfo
            {
                samplingRate = _playbackSamplingRate,
                channels = _playbackChannelNum,
                originalGameObjectId = int.MinValue
            };
            if (info.samplingRate <= 0 || info.channels <= 0) return false;
            return true;
        }

        // True if any of the first `count` samples lies outside [-threshold, threshold]. Stops at the first such
        // sample, so blocks with sound cost only a few comparisons; only silent blocks are scanned completely.
        public static bool ContainsSignal(float[] data, int count, float threshold)
        {
            if (data == null)
                return false;
            if (count > data.Length)
                count = data.Length;
            for (int i = 0; i < count; ++i)
            {
                float s = data[i];
                if (s > threshold || s < -threshold)
                    return true;
            }
            return false;
        }

        // Decides whether a recorded block is passed to the plugin. The first block of a source is always written,
        // so the source (with its sampling rate and channels) exists in the recording even if it stays silent, and
        // e.g. an avatar's voice can still be rerecorded later.
        protected bool ShouldRecordChunk(float[] data, int count)
        {
            if (!_wroteFirstChunk || controller == null || !controller.skipSilentAudio ||
                ContainsSignal(data, count, controller.silenceThreshold))
            {
                _wroteFirstChunk = true;
                _recordedChunks++;
                return true;
            }

            _skippedSilentChunks++;
            return false;
        }

        public override void OnRecordingStart()
        {
            base.OnRecordingStart();
            _wroteFirstChunk = false;
            _recordedChunks = 0;
            _skippedSilentChunks = 0;
        }

        public override void OnRecordingEnd()
        {
            base.OnRecordingEnd();
            if (RecordingLogger.IsEnabled(LogLevel.Info))
                RecordingLogger.LogInfo(GetType().Name, "Sound " + id + " (" + name + "): " + _recordedChunks +
                                                         " audio blocks recorded, " + _skippedSilentChunks +
                                                         " silent blocks skipped.", this);
        }

        public void SuspendPlayback()
        {
            if (_source != null) _source.Stop();
        }

        public void ResumePlayback(float time)
        {
            if (_source != null) _source.Stop();
            if (_clip != null) _clip.SetData(new float[_clip.samples * _clip.channels], 0);
            _audioWritePos = 0;
            _nextSoundReplayTime = time;
            _lastReplayTime = float.NegativeInfinity;
        }

        public override void OnDestroy()
        {
            base.OnDestroy();

            if (_source != null)
                Destroy(_source);
            if (_clip != null) Destroy(_clip);
        }

        protected void InitializeReplayData()
        {
            int recorderId = controller.RecorderID;
            
            _playbackSamplingRate = GetSamplingRate(recorderId, id);
            
            _playbackChannelNum = GetChannelNum(recorderId, id);

            if(RecordingLogger.IsEnabled(LogLevel.Info))
                RecordingLogger.LogInfo(GetType().Name, "Playback sampling rate: " + _playbackSamplingRate + ", Playback channel num: " + _playbackChannelNum, this);

            if (_playbackSamplingRate < 0)
                _playbackSamplingRate = 16000;

            if (_playbackChannelNum < 1)
                _playbackChannelNum = 1;

            _clip = AudioClip.Create("AudioReplay" + id, _playbackSamplingRate * 10, _playbackChannelNum,
                _playbackSamplingRate, false);
            if (_source == null)
            {
                _audioSourceGo = gameObject;
                _audioSourceGo.transform.parent = controller.gameObject.transform;
                _source = _audioSourceGo.GetComponent<AudioSource>();
                if (_source == null)
                    _source = _audioSourceGo.AddComponent<AudioSource>();
            }

            _source.clip = _clip;
            _source.loop = true;
            _initializedReplay = true;

            _source.spatialBlend = replaySpatialBlend;
            _source.spatialize = replaySpatialBlend > 0f;
            _source.volume = 1f;

            SoundRecordingStepsPerSecond = _playbackSamplingRate / 1024;
        }

        unsafe public override bool Replay(float replayTime)
        {
            if (inRerecordingMode) 
                return true;
            
            if (!_initializedReplay)
                InitializeReplayData();

            if (_targetGo != null)
            {
                _audioSourceGo.transform.position = _targetGo.transform.position;
                _audioSourceGo.transform.rotation = _targetGo.transform.rotation;
            }
            
            if (replayTime - _lastReplayTime == 0.0f || controller.PlaybackIsPaused)
                _source.Pause();
            else if (!_source.isPlaying)
                _source.Play();

            if (Mathf.Abs(replayTime - _lastReplayTime) >= 0.5f)
            {
                _audioWritePos = (int)((_source.time / _clip.length) * _clip.samples);
                _nextSoundReplayTime = replayTime;
            }
            
            bool newData = false;
            if (replayTime >= _nextSoundReplayTime - 1.0f)
            {
                float loadTime = _nextSoundReplayTime;

                fixed (float* p = _soundDTO)
                {
                    fixed (int* u = _goIDDTO)
                    {
                        // load the audio data for the next 3 seconds and insert it into the audio clip
                        for (int i = 0; i < 3 * SoundRecordingStepsPerSecond; i++)
                        {
                            int result = -1;

                            if (loadTime < controller.GetRecordingDuration())
                            {
                                result = GetSoundChunkAndGOInformationForTime(controller.RecorderID, id, loadTime,
                                    (IntPtr)p, (IntPtr)u);

                                if (result < 1)
                                {
                                    if(RecordingLogger.IsEnabled(LogLevel.Warning))
                                        RecordingLogger.LogWarning(GetType().Name,
                                        "Could not get new sound data! Reason: GetSoundChunkForTime returned a negative value for sound with id: " +
                                        id + " for time: " + loadTime, this);
                                    break;
                                }

                                if (controller.recorderState.originalIdGameObjects.ContainsKey(_goIDDTO[0]))
                                {
                                    _targetGo = controller.recorderState.originalIdGameObjects[_goIDDTO[0]];
                                }

                                bool setData = false;

                                if (result == 1000)
                                {
                                    RecordingLogger.LogWarning(GetType().Name, "Received empty data for sound with id: " + id, this);
                                    setData = _clip.SetData(_emptySound, _audioWritePos % _clip.samples);
                                }
                                else
                                {
                                    int index = -1;
                                    for (int j = 0; j < _replayAudioData.Length; ++j)
                                        if (_replayAudioData[j].Length == result)
                                            index = j;

                                    if (index == -1)
                                    {
                                        float[] tmpArray = new float[result];
                                        if(RecordingLogger.IsEnabled(LogLevel.Info))
                                            RecordingLogger.LogInfo(GetType().Name, "New sound array is allocated! Length: " + result, this);
                                        Array.Copy(_soundDTO, _soundDTO.GetLowerBound(0), tmpArray,
                                            tmpArray.GetLowerBound(0), result);
                                        setData = _clip.SetData(tmpArray, _audioWritePos % _clip.samples);
                                    }
                                    else
                                    {
                                        Array.Copy(_soundDTO, _soundDTO.GetLowerBound(0), _replayAudioData[index],
                                            _replayAudioData[index].GetLowerBound(0), result);
                                        setData = _clip.SetData(_replayAudioData[index],
                                            _audioWritePos % _clip.samples);
                                    }
                                }


                                if (!setData && RecordingLogger.IsEnabled(LogLevel.Error))
                                    RecordingLogger.LogError(GetType().Name, "Could not set audio data!", this);
                                else
                                    newData = true;


                                _audioWritePos += result / _playbackChannelNum;
                                loadTime += (result / _playbackChannelNum) / (float)_playbackSamplingRate;
                            }
                        }

                        _nextSoundReplayTime = loadTime;
                    }
                }
            }
            else
            {
                newData = true;
            }

            _lastReplayTime = replayTime;

            return newData;
        }

        public AudioSource GetAudioSource()
        {
            return _source;
        }
    }
}
