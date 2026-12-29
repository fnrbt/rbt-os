// XAudio 2.7 as an application of the DirectX SDK of June 2010 sees it. This is written apart from
// ../xaudio2_7.h, so that a slip in either shows. Only what 2.8 left alone is the SDK's own: the mastering
// voice, the callbacks and the structures.
#pragma once
#include <windows.h>
#include <xaudio2.h>

static const GUID CLSID_Audio = {0x5a508685, 0xa254, 0x4fba, {0x9b, 0x82, 0x9a, 0x24, 0xb0, 0x03, 0x06, 0xaf}};
static const GUID IID_Audio = {0x8bcf1f58, 0x9fe7, 0x4583, {0x8a, 0xc6, 0xe2, 0xad, 0xc4, 0x65, 0xc8, 0xbb}};

#pragma pack(push, 1)
struct DeviceDetails {
    WCHAR id[256], name[256];
    UINT32 role;
    WAVEFORMATEXTENSIBLE format;
};
struct VoiceDetails { UINT32 flags, channels, rate; };
#pragma pack(pop)

typedef struct Audio Audio;
typedef struct Source Source;
struct SourceMethods {
    // IXAudio2Voice
    void (WINAPI *GetVoiceDetails)(Source *, struct VoiceDetails *);
    HRESULT (WINAPI *SetOutputVoices)(Source *, const XAUDIO2_VOICE_SENDS *);
    HRESULT (WINAPI *SetEffectChain)(Source *, const XAUDIO2_EFFECT_CHAIN *);
    HRESULT (WINAPI *EnableEffect)(Source *, UINT32, UINT32);
    HRESULT (WINAPI *DisableEffect)(Source *, UINT32, UINT32);
    void (WINAPI *GetEffectState)(Source *, UINT32, BOOL *);
    HRESULT (WINAPI *SetEffectParameters)(Source *, UINT32, const void *, UINT32, UINT32);
    HRESULT (WINAPI *GetEffectParameters)(Source *, UINT32, void *, UINT32);
    HRESULT (WINAPI *SetFilterParameters)(Source *, const XAUDIO2_FILTER_PARAMETERS *, UINT32);
    void (WINAPI *GetFilterParameters)(Source *, XAUDIO2_FILTER_PARAMETERS *);
    HRESULT (WINAPI *SetOutputFilterParameters)(Source *, IXAudio2Voice *, const XAUDIO2_FILTER_PARAMETERS *, UINT32);
    void (WINAPI *GetOutputFilterParameters)(Source *, IXAudio2Voice *, XAUDIO2_FILTER_PARAMETERS *);
    HRESULT (WINAPI *SetVolume)(Source *, float, UINT32);
    void (WINAPI *GetVolume)(Source *, float *);
    HRESULT (WINAPI *SetChannelVolumes)(Source *, UINT32, const float *, UINT32);
    void (WINAPI *GetChannelVolumes)(Source *, UINT32, float *);
    HRESULT (WINAPI *SetOutputMatrix)(Source *, IXAudio2Voice *, UINT32, UINT32, const float *, UINT32);
    void (WINAPI *GetOutputMatrix)(Source *, IXAudio2Voice *, UINT32, UINT32, float *);
    void (WINAPI *DestroyVoice)(Source *);
    // IXAudio2SourceVoice
    HRESULT (WINAPI *Start)(Source *, UINT32, UINT32);
    HRESULT (WINAPI *Stop)(Source *, UINT32, UINT32);
    HRESULT (WINAPI *SubmitSourceBuffer)(Source *, const XAUDIO2_BUFFER *, const XAUDIO2_BUFFER_WMA *);
    HRESULT (WINAPI *FlushSourceBuffers)(Source *);
    HRESULT (WINAPI *Discontinuity)(Source *);
    HRESULT (WINAPI *ExitLoop)(Source *, UINT32);
    void (WINAPI *GetState)(Source *, XAUDIO2_VOICE_STATE *); // 2.8 added Flags.
    HRESULT (WINAPI *SetFrequencyRatio)(Source *, float, UINT32);
    void (WINAPI *GetFrequencyRatio)(Source *, float *);
    HRESULT (WINAPI *SetSourceSampleRate)(Source *, UINT32);
};
struct Source { const struct SourceMethods *lpVtbl; };
// Apart from that argument, the SDK's vtable for 2.8 is the same.
#define SAME_SLOT(method) (__builtin_offsetof(struct SourceMethods, method) == __builtin_offsetof(IXAudio2SourceVoiceVtbl, method))
_Static_assert(sizeof(struct SourceMethods) == sizeof(IXAudio2SourceVoiceVtbl) && SAME_SLOT(DestroyVoice) && SAME_SLOT(Start) &&
               SAME_SLOT(SubmitSourceBuffer) && SAME_SLOT(ExitLoop) && SAME_SLOT(GetState) && SAME_SLOT(SetFrequencyRatio) &&
               SAME_SLOT(SetSourceSampleRate), "IXAudio2SourceVoice's slots");
#undef SAME_SLOT
typedef IXAudio2MasteringVoice Mastering;
struct AudioMethods {
    HRESULT (WINAPI *QueryInterface)(Audio *, REFIID, void **);
    ULONG (WINAPI *AddRef)(Audio *);
    ULONG (WINAPI *Release)(Audio *);
    HRESULT (WINAPI *GetDeviceCount)(Audio *, UINT32 *);
    HRESULT (WINAPI *GetDeviceDetails)(Audio *, UINT32, struct DeviceDetails *);
    HRESULT (WINAPI *Initialize)(Audio *, UINT32, UINT32);
    HRESULT (WINAPI *RegisterForCallbacks)(Audio *, IXAudio2EngineCallback *);
    void (WINAPI *UnregisterForCallbacks)(Audio *, IXAudio2EngineCallback *);
    HRESULT (WINAPI *CreateSourceVoice)(Audio *, Source **, const WAVEFORMATEX *, UINT32, float, IXAudio2VoiceCallback *,
                                        const XAUDIO2_VOICE_SENDS *, const XAUDIO2_EFFECT_CHAIN *);
    HRESULT (WINAPI *CreateSubmixVoice)(Audio *, IXAudio2SubmixVoice **, UINT32, UINT32, UINT32, UINT32,
                                        const XAUDIO2_VOICE_SENDS *, const XAUDIO2_EFFECT_CHAIN *);
    HRESULT (WINAPI *CreateMasteringVoice)(Audio *, Mastering **, UINT32, UINT32, UINT32, UINT32,
                                           const XAUDIO2_EFFECT_CHAIN *);
    HRESULT (WINAPI *StartEngine)(Audio *);
    void (WINAPI *StopEngine)(Audio *);
    HRESULT (WINAPI *CommitChanges)(Audio *, UINT32);
    void (WINAPI *GetPerformanceData)(Audio *, XAUDIO2_PERFORMANCE_DATA *);
    void (WINAPI *SetDebugConfiguration)(Audio *, const XAUDIO2_DEBUG_CONFIGURATION *, void *);
};
struct Audio { const struct AudioMethods *lpVtbl; };

#define CALL(object, method, ...) (object)->lpVtbl->method((object), ##__VA_ARGS__)
