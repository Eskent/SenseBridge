namespace SenseBridge.Protocol.DualSense;

/// <summary>All DualSense byte constants. Each one is described in docs/PROTOCOL.md (section in comments).</summary>
internal static class DS
{
    // §3.1 / §4.1 report framing
    public const byte InputUsbId = 0x01;
    public const int InputUsbSize = 64;
    public const byte InputBtId = 0x31;
    public const int InputBtSize = 78;
    public const int InputBtSimpleSize = 10;
    public const byte OutputUsbId = 0x02;
    public const int OutputUsbSize = 63;
    public const byte OutputBtId = 0x31;
    public const int OutputBtSize = 78;
    public const byte OutputBtTag = 0x10;

    // §6 feature reports
    public const byte FeatureCalibration = 0x05;
    public const int FeatureCalibrationSize = 41;
    public const byte FeaturePairing = 0x09;
    public const int FeaturePairingSize = 20;
    public const byte FeatureFirmware = 0x20;
    public const int FeatureFirmwareSize = 64;

    // §3.2 input payload offsets
    public const int InLX = 0, InLY = 1, InRX = 2, InRY = 3, InL2 = 4, InR2 = 5, InSeq = 6;
    public const int InButtons = 7;
    public const int InGyro = 15, InAccel = 21, InTimestamp = 27;
    public const int InTouch = 32;
    public const int InStatus = 52;

    // §4.2 output common offsets
    public const int OutFlag0 = 0, OutFlag1 = 1;
    public const int OutMotorRight = 2, OutMotorLeft = 3;
    public const int OutHeadphoneVolume = 4, OutSpeakerVolume = 5, OutAudioControl = 7;
    public const int OutMuteLed = 8;
    public const int OutRightTrigger = 10, OutLeftTrigger = 21;
    public const int OutAudioControl2 = 37;
    public const int OutFlag2 = 38;
    public const int OutLightbarSetup = 41;
    public const int OutPlayerLeds = 43;
    public const int OutLightbarR = 44, OutLightbarG = 45, OutLightbarB = 46;
    public const int OutCommonSize = 47;

    // §4.3 valid flags
    public const byte Flag0CompatibleVibration = 0x01;
    public const byte Flag0HapticsSelect = 0x02;
    public const byte Flag0RightTrigger = 0x04;
    public const byte Flag0LeftTrigger = 0x08;
    public const byte Flag0HeadphoneVolume = 0x10;
    public const byte Flag0SpeakerVolume = 0x20;
    public const byte Flag0AudioControl = 0x80;
    public const byte Flag1MicMuteLed = 0x01;
    public const byte Flag1Lightbar = 0x04;
    public const byte Flag1ReleaseLeds = 0x08;
    public const byte Flag1PlayerLeds = 0x10;
    public const byte Flag1AudioControl2 = 0x80;
    public const byte Flag2LightbarSetup = 0x02;
    public const byte Flag2CompatibleVibration2 = 0x04;
    public const byte LightbarSetupLightOut = 0x02;

    // §4.4 sound route
    public const byte AudioPathSpeaker = 0x30;    // output path 3: the right channel to the speaker, headset muted
    public const byte SpeakerVolumeMin = 0x3D, SpeakerVolumeMax = 0x64;
    public const byte HeadphoneVolumeMax = 0x7F;
    public const byte SpeakerPreamp = 0x02;       // +6 dB

    // §3.7
    public const ushort VibrationV2MinUpdateVersion = 0x0215; // 2.21
}
