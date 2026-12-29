// What XAudio 2.7 (DirectX SDK, June 2010) has that the SDK's header, for 2.8 and later, does not.
//
// The callback interfaces are the same. IXAudio2SourceVoice differs in GetState, which takes no Flags,
// and so is declared here. IXAudio2MasteringVoice has no methods of its own, so it is an IXAudio2Voice.
#pragma once
#include <stddef.h>
#include <windows.h>
#include <xaudio2.h>

DEFINE_GUID(CLSID_XAudio27, 0x5a508685, 0xa254, 0x4fba, 0x9b, 0x82, 0x9a, 0x24, 0xb0, 0x03, 0x06, 0xaf);
DEFINE_GUID(IID_IXAudio27, 0x8bcf1f58, 0x9fe7, 0x4583, 0x8a, 0xc6, 0xe2, 0xad, 0xc4, 0x65, 0xc8, 0xbb);

#pragma pack(push, 1)
typedef struct {
    WCHAR DeviceID[256], DisplayName[256];
    XAUDIO2_DEVICE_ROLE Role;
    WAVEFORMATEXTENSIBLE OutputFormat;
} XAUDIO27_DEVICE_DETAILS;
typedef struct { UINT32 CreationFlags, InputChannels, InputSampleRate; } XAUDIO27_VOICE_DETAILS;
#pragma pack(pop)

_Static_assert(sizeof(XAUDIO2_BUFFER) == 44 && sizeof(XAUDIO2_VOICE_STATE) == 20 && sizeof(XAUDIO2_VOICE_SENDS) == 12 &&
               sizeof(XAUDIO27_DEVICE_DETAILS) == 1068 && sizeof(XAUDIO2_PERFORMANCE_DATA) == 64, "packed structures");

// Each method has the slot that it has in the SDK's vtable.
typedef struct IXAudio27SourceVoice { const struct IXAudio27SourceVoiceVtbl *lpVtbl; } IXAudio27SourceVoice;
typedef struct IXAudio27SourceVoiceVtbl {
    void (WINAPI *GetVoiceDetails)(IXAudio27SourceVoice *, XAUDIO27_VOICE_DETAILS *);
    HRESULT (WINAPI *SetOutputVoices)(IXAudio27SourceVoice *, const XAUDIO2_VOICE_SENDS *);
    HRESULT (WINAPI *SetEffectChain)(IXAudio27SourceVoice *, const XAUDIO2_EFFECT_CHAIN *);
    HRESULT (WINAPI *EnableEffect)(IXAudio27SourceVoice *, UINT32 effect, UINT32 operationSet);
    HRESULT (WINAPI *DisableEffect)(IXAudio27SourceVoice *, UINT32 effect, UINT32 operationSet);
    void (WINAPI *GetEffectState)(IXAudio27SourceVoice *, UINT32 effect, BOOL *);
    HRESULT (WINAPI *SetEffectParameters)(IXAudio27SourceVoice *, UINT32 effect, const void *, UINT32 bytes, UINT32 operationSet);
    HRESULT (WINAPI *GetEffectParameters)(IXAudio27SourceVoice *, UINT32 effect, void *, UINT32 bytes);
    HRESULT (WINAPI *SetFilterParameters)(IXAudio27SourceVoice *, const XAUDIO2_FILTER_PARAMETERS *, UINT32 operationSet);
    void (WINAPI *GetFilterParameters)(IXAudio27SourceVoice *, XAUDIO2_FILTER_PARAMETERS *);
    HRESULT (WINAPI *SetOutputFilterParameters)(IXAudio27SourceVoice *, IXAudio2Voice *, const XAUDIO2_FILTER_PARAMETERS *,
                                                UINT32 operationSet);
    void (WINAPI *GetOutputFilterParameters)(IXAudio27SourceVoice *, IXAudio2Voice *, XAUDIO2_FILTER_PARAMETERS *);
    HRESULT (WINAPI *SetVolume)(IXAudio27SourceVoice *, float, UINT32 operationSet);
    void (WINAPI *GetVolume)(IXAudio27SourceVoice *, float *);
    HRESULT (WINAPI *SetChannelVolumes)(IXAudio27SourceVoice *, UINT32 channels, const float *, UINT32 operationSet);
    void (WINAPI *GetChannelVolumes)(IXAudio27SourceVoice *, UINT32 channels, float *);
    HRESULT (WINAPI *SetOutputMatrix)(IXAudio27SourceVoice *, IXAudio2Voice *, UINT32 sources, UINT32 destinations, const float *,
                                      UINT32 operationSet);
    void (WINAPI *GetOutputMatrix)(IXAudio27SourceVoice *, IXAudio2Voice *, UINT32 sources, UINT32 destinations, float *);
    void (WINAPI *DestroyVoice)(IXAudio27SourceVoice *);
    HRESULT (WINAPI *Start)(IXAudio27SourceVoice *, UINT32 flags, UINT32 operationSet);
    HRESULT (WINAPI *Stop)(IXAudio27SourceVoice *, UINT32 flags, UINT32 operationSet);
    HRESULT (WINAPI *SubmitSourceBuffer)(IXAudio27SourceVoice *, const XAUDIO2_BUFFER *, const XAUDIO2_BUFFER_WMA *);
    HRESULT (WINAPI *FlushSourceBuffers)(IXAudio27SourceVoice *);
    HRESULT (WINAPI *Discontinuity)(IXAudio27SourceVoice *);
    HRESULT (WINAPI *ExitLoop)(IXAudio27SourceVoice *, UINT32 operationSet);
    void (WINAPI *GetState)(IXAudio27SourceVoice *, XAUDIO2_VOICE_STATE *); // No Flags, which came with 2.8
    HRESULT (WINAPI *SetFrequencyRatio)(IXAudio27SourceVoice *, float, UINT32 operationSet);
    void (WINAPI *GetFrequencyRatio)(IXAudio27SourceVoice *, float *);
    HRESULT (WINAPI *SetSourceSampleRate)(IXAudio27SourceVoice *, UINT32);
} IXAudio27SourceVoiceVtbl;
_Static_assert(offsetof(IXAudio27SourceVoiceVtbl, Start) == 19 * sizeof(void *) &&
               offsetof(IXAudio27SourceVoiceVtbl, GetState) == 25 * sizeof(void *) &&
               sizeof(IXAudio27SourceVoiceVtbl) == 29 * sizeof(void *), "IXAudio2SourceVoice's slots");

typedef struct IXAudio27 { const struct IXAudio27Vtbl *lpVtbl; } IXAudio27;
typedef struct IXAudio27Vtbl {
    HRESULT (WINAPI *QueryInterface)(IXAudio27 *, REFIID, void **);
    ULONG (WINAPI *AddRef)(IXAudio27 *);
    ULONG (WINAPI *Release)(IXAudio27 *);
    HRESULT (WINAPI *GetDeviceCount)(IXAudio27 *, UINT32 *);
    HRESULT (WINAPI *GetDeviceDetails)(IXAudio27 *, UINT32 index, XAUDIO27_DEVICE_DETAILS *);
    HRESULT (WINAPI *Initialize)(IXAudio27 *, UINT32 flags, XAUDIO2_PROCESSOR);
    HRESULT (WINAPI *RegisterForCallbacks)(IXAudio27 *, IXAudio2EngineCallback *);
    void (WINAPI *UnregisterForCallbacks)(IXAudio27 *, IXAudio2EngineCallback *);
    HRESULT (WINAPI *CreateSourceVoice)(IXAudio27 *, IXAudio27SourceVoice **, const WAVEFORMATEX *, UINT32 flags,
                                        float maxRatio, IXAudio2VoiceCallback *, const XAUDIO2_VOICE_SENDS *,
                                        const XAUDIO2_EFFECT_CHAIN *);
    HRESULT (WINAPI *CreateSubmixVoice)(IXAudio27 *, IXAudio2SubmixVoice **, UINT32 channels, UINT32 rate, UINT32 flags,
                                        UINT32 stage, const XAUDIO2_VOICE_SENDS *, const XAUDIO2_EFFECT_CHAIN *);
    HRESULT (WINAPI *CreateMasteringVoice)(IXAudio27 *, IXAudio2MasteringVoice **, UINT32 channels, UINT32 rate,
                                           UINT32 flags, UINT32 device, const XAUDIO2_EFFECT_CHAIN *);
    HRESULT (WINAPI *StartEngine)(IXAudio27 *);
    void (WINAPI *StopEngine)(IXAudio27 *);
    HRESULT (WINAPI *CommitChanges)(IXAudio27 *, UINT32 operationSet);
    void (WINAPI *GetPerformanceData)(IXAudio27 *, XAUDIO2_PERFORMANCE_DATA *);
    void (WINAPI *SetDebugConfiguration)(IXAudio27 *, const XAUDIO2_DEBUG_CONFIGURATION *, void *);
} IXAudio27Vtbl;
