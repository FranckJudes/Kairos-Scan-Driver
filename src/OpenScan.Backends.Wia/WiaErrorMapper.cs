using OpenScan.Contracts;

namespace OpenScan.Backends.Wia;


public static class WiaErrorMapper
{
    // Valeurs de wiadef.h (« WIA Error Codes », documentation Microsoft)
    public const int GeneralError = unchecked((int)0x80210001);
    public const int PaperJam = unchecked((int)0x80210002);
    public const int PaperEmpty = unchecked((int)0x80210003);
    public const int PaperProblem = unchecked((int)0x80210004);
    public const int Offline = unchecked((int)0x80210005);
    public const int Busy = unchecked((int)0x80210006);
    public const int WarmingUp = unchecked((int)0x80210007);
    public const int UserIntervention = unchecked((int)0x80210008);
    public const int ItemDeleted = unchecked((int)0x80210009);
    public const int DeviceCommunication = unchecked((int)0x8021000A);
    public const int DeviceLocked = unchecked((int)0x8021000D);
    public const int DriverException = unchecked((int)0x8021000E);
    public const int InvalidDriverResponse = unchecked((int)0x8021000F);
    public const int NoDeviceAvailable = unchecked((int)0x80210015);
    public const int CoverOpen = unchecked((int)0x80210016);
    public const int MultiFeed = unchecked((int)0x80210020);

    public static bool IsFeederEmpty(int hResult) => hResult == PaperEmpty;

    public static ErrorCode MapErrorCode(int hResult) => hResult switch
    {
        PaperJam or PaperProblem => ErrorCode.PaperJam,
        MultiFeed => ErrorCode.MultiFeed,
        Offline or ItemDeleted or NoDeviceAvailable => ErrorCode.ScannerDisconnected,
        Busy or WarmingUp or DeviceLocked => ErrorCode.ScannerBusy,
        DeviceCommunication or DriverException or InvalidDriverResponse => ErrorCode.DriverError,
        _ => ErrorCode.AcquisitionError
    };

    /// <summary>Message destiné à l'utilisateur : celui de Windows est souvent un simple code.</summary>
    public static string Describe(int hResult, string fallback) => hResult switch
    {
        PaperJam => "Bourrage papier dans le scanner.",
        PaperEmpty => "Aucune feuille dans le chargeur.",
        PaperProblem => "Problème d'alimentation du papier.",
        Offline or ItemDeleted or NoDeviceAvailable => "Scanner hors ligne : vérifiez qu'il est allumé et branché.",
        Busy or DeviceLocked => "Scanner occupé : fermez les autres logiciels qui l'utilisent, puis réessayez.",
        WarmingUp => "Le scanner préchauffe : réessayez dans quelques instants.",
        UserIntervention => "Le scanner demande une intervention : vérifiez son écran, son alimentation et ses câbles.",
        DeviceCommunication => "Communication avec le scanner impossible : vérifiez le câble, puis réessayez.",
        CoverOpen => "Un capot du scanner est ouvert.",
        MultiFeed => "Plusieurs feuilles sont passées en même temps.",
        _ => $"Erreur du scanner (0x{unchecked((uint)hResult):X8}) : {fallback}"
    };

    public static bool IsRecoverable(ErrorCode code) =>
        code is ErrorCode.PaperJam or ErrorCode.MultiFeed or ErrorCode.NoPaper;
}
