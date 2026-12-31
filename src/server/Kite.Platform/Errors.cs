namespace Kite.Platform;

/// <summary>
/// Business error with a stable code for support and the UI (blueprint 21.4, 22.2).
/// The API turns it into RFC 9457 Problem Details.
/// </summary>
public class KiteException : Exception
{
    public KiteException(string code, string message, int httpStatus = 400, string? field = null)
        : base(message)
    {
        Code = code;
        HttpStatus = httpStatus;
        Field = field;
    }

    public KiteException() : this(ErrorCodes.Internal, "Unexpected error.", 500) { }
    public KiteException(string message) : this(ErrorCodes.Validation, message) { }
    public KiteException(string message, Exception inner) : base(message, inner) { Code = ErrorCodes.Internal; HttpStatus = 500; }

    public string Code { get; } = ErrorCodes.Internal;
    public int HttpStatus { get; } = 500;
    public string? Field { get; }
}

public static class ErrorCodes
{
    public const string Validation = "VAL-001";
    public const string NotFound = "GEN-404";
    public const string Conflict = "GEN-409";
    public const string VersionMismatch = "GEN-412";
    public const string Internal = "GEN-500";

    public const string SetupAlreadyDone = "SET-001";
    public const string SetupCodeInvalid = "SET-002";
    public const string SetupRequired = "SET-003";

    public const string Unauthenticated = "AUTH-401";
    public const string Forbidden = "AUTH-403";
    public const string BadCredentials = "AUTH-001";
    public const string AccountLocked = "AUTH-002";
    public const string AccountDisabled = "AUTH-003";
    public const string MfaRequired = "AUTH-004";
    public const string MfaInvalid = "AUTH-005";
    public const string PasswordPolicy = "AUTH-006";
    public const string TerminalNotActive = "AUTH-007";
    public const string PinNotSet = "AUTH-008";
    public const string PasswordChangeRequired = "AUTH-009";

    public const string ModuleDisabled = "MOD-403";
    public const string ModuleDependency = "MOD-001";
    public const string ModuleAlwaysOn = "MOD-002";

    public const string SystemRoleLocked = "IAM-001";
    public const string LastOwner = "IAM-002";

    // Phase 3: servers and certificates
    public const string NotHeadOffice = "SRV-001";
    public const string RegistrationTokenInvalid = "SRV-002";
    public const string BranchHasServer = "SRV-003";
    public const string ServerVersionMismatch = "SRV-004";
    public const string CertificateRejected = "SRV-005";
    public const string HeadOfficeUnreachable = "SRV-006";
    public const string FingerprintMismatch = "SRV-007";
    public const string AuthorityNotReady = "SRV-008";
    public const string ServerRevoked = "SRV-009";
    // 0.13.1: moving KITE to a new PC by restoring a backup
    public const string ServerMoved = "SRV-010";          // this PC was replaced by another one (restored from its backup)
    public const string MoveUnfinished = "SRV-011";       // a restored branch server must reach head office once before it works
    public const string BranchServerMoved = "SRV-012";    // head office to a branch server's old PC: it moved to another PC

    // Phase 3: licence (blueprint 24.5)
    public const string NoLicence = "LIC-001";
    public const string LicenceExpired = "LIC-002";
    public const string Suspended = "LIC-003";
    public const string LicenceLimit = "LIC-004";
    public const string ModuleNotLicensed = "LIC-005";
    public const string LicenceFileInvalid = "LIC-010";
    public const string LicenceSignatureInvalid = "LIC-011";
    public const string LicenceOtherProduct = "LIC-012";
    public const string LicenceOtherInstallation = "LIC-013";
    public const string LicenceKeyMissing = "LIC-014";
    public const string LicenceOlder = "LIC-015";

    // Phase 3: backups (blueprint 19)
    public const string BackupNotConfigured = "BAK-001";
    public const string BackupBusy = "BAK-002";
    public const string BackupFailed = "BAK-003";
    public const string RestoreRefused = "BAK-004";       // this backup cannot be restored here (kind, format, version, already set up)
    public const string RecoveryKeyWrong = "BAK-005";     // the recovery key does not open this backup
    public const string RestoreFailed = "BAK-006";        // the restore stopped; this PC was put back as it was
    public const string Restoring = "BAK-007";            // a restore is running on this PC

    // Phase 4: catalog, inventory and POS (blueprint 10, 16.3)
    public const string NoPrice = "CAT-001";
    public const string BarcodeUnknown = "CAT-002";
    public const string SerializedNotYet = "CAT-003";
    public const string ItemInactive = "CAT-004";
    public const string InsufficientStock = "INV-001";
    public const string CountClosed = "INV-002";
    public const string NoOpenShift = "POS-001";
    public const string ShiftAlreadyOpen = "POS-002";
    public const string ShiftNotYours = "POS-003";
    public const string NotATerminal = "POS-004";
    public const string PaymentMismatch = "POS-005";
    public const string BelowMinimumPrice = "POS-006";
    public const string DiscountAboveLimit = "POS-007";
    public const string ApprovalInvalid = "POS-008";
    public const string ReturnWindow = "POS-009";
    public const string ReturnTooMany = "POS-010";
    public const string RefundMethod = "POS-011";
    public const string CashRefundCap = "POS-012";
    public const string VoidNotAllowed = "POS-013";
    public const string VarianceNeedsAcceptance = "POS-014";
    public const string SaleChanged = "POS-015";
    public const string CustomerRequired = "POS-016";
    public const string TerminalKeyInvalid = "POS-017";
    public const string EmergencyRecordInvalid = "POS-018";
    public const string EmergencyNotEnabled = "POS-019";
    public const string PrinterUnreachable = "PRN-001";

    // Phase 5: device units, inspections and refurbishment (blueprint 11, 12)
    public const string ImeiInvalid = "DEV-001";
    public const string DeviceUnitRequired = "DEV-002";
    public const string DeviceNotFound = "DEV-003";
    public const string DeviceNotAvailable = "DEV-004";
    public const string DeviceReserved = "DEV-005";
    public const string DeviceTransition = "DEV-006";
    public const string DeviceIdentifierTaken = "DEV-007";
    public const string DeviceDamaged = "DEV-008";
    public const string DeviceMismatch = "DEV-009";
    public const string RefurbOrderState = "DEV-010";
    public const string InspectionIncomplete = "DEV-011";
    public const string DeviceUnitCount = "DEV-012";
    public const string DeviceLedger = "DEV-013";
    public const string ImeiBlocked = "DEV-014";
    public const string CentralCheckPending = "DEV-015";
    public const string DeviceWrongModel = "DEV-016";
    public const string SerialFormat = "DEV-017";
    public const string DeviceOnHold = "DEV-018";
    public const string DeviceCountState = "DEV-019";
    // Phase 7: trade-ins and store credit
    public const string TradeInState = "TRD-001";
    public const string TradeInApprovalNeeded = "TRD-002";
    public const string TradeInConsent = "TRD-003";
    public const string TradeInDevice = "TRD-004";
    public const string TradeInSettlement = "TRD-005";
    public const string StoreCreditShort = "TRD-006";
    public const string TradeInCivilId = "TRD-007";
    public const string TradeInNoValue = "TRD-008";
    // Phase 8: repairs and WhatsApp
    public const string RepairTransition = "REP-001";
    public const string RepairState = "REP-002";
    public const string RepairDepositShort = "REP-003";
    public const string RepairCollection = "REP-004";
    public const string RepairEstimate = "REP-005";
    public const string RepairPasscode = "REP-006";
    public const string RepairNotFound = "REP-007";
    public const string WhatsAppState = "WA-001";
    public const string WhatsAppWindow = "WA-002";
    public const string WhatsAppConsent = "WA-003";
    public const string WebAddress = "WA-004";
    public const string PartsReserved = "PRT-001";
    public const string RepairCorrection = "REP-008";
    public const string CommissionRule = "COM-001";
    public const string CommissionState = "COM-002";
    public const string CommissionShares = "COM-003";
    public const string CommissionPayout = "COM-004";
    public const string CreditNoAccount = "CRD-001";
    public const string CreditHold = "CRD-002";
    public const string CreditLimit = "CRD-003";
    public const string CreditApprovalRequired = "CRD-004";
    public const string CreditAllocation = "CRD-005";
    public const string CreditAllowance = "CRD-006";
    public const string CreditItems = "CRD-007";
    public const string CreditHeadOffice = "CRD-008";
    public const string CreditRefund = "CRD-009";
    public const string SupplierState = "SUP-001";
    // Phase 11: purchasing (16) and accounting (17)
    public const string PurchOrderState = "PUR-001";
    public const string PurchQuantity = "PUR-002";
    public const string PurchInvoiceState = "PUR-003";
    public const string PurchMatch = "PUR-004";
    public const string PurchAllocation = "PUR-005";
    public const string PurchApprovalLimit = "PUR-006";
    public const string PurchSupplierNotAllowed = "PUR-007";
    public const string PurchDuplicateInvoice = "PUR-008";
    public const string PurchReturnState = "PUR-009";
    public const string PeriodClosed = "ACC-001";
    public const string JournalUnbalanced = "ACC-002";
    public const string ManualJournalState = "ACC-003";
    public const string ControlAccount = "ACC-004";
    public const string SecondApprover = "ACC-005";
    public const string VatReturnState = "ACC-006";
    public const string VatPeriodOpen = "ACC-007";
    public const string YearEndState = "ACC-008";
    public const string AccountInUse = "ACC-009";
    public const string CardSettlementTooMuch = "ACC-010";
    // Phase 12: synchronisation (7, 8) and interbranch transfers (16.4)
    public const string SyncSequenceGap = "SYN-001";
    public const string SyncOriginMismatch = "SYN-002";
    public const string SyncSignature = "SYN-003";
    public const string SyncVersion = "SYN-004";
    public const string HeadOfficeData = "SYN-005";
    public const string SyncFile = "SYN-006";
    public const string SyncConflictState = "SYN-007";
    public const string SyncBehind = "SYN-008";
    public const string TransferState = "TRF-001";
    public const string TransferQuantity = "TRF-002";
    public const string TransferBranch = "TRF-003";
    public const string TransferUnit = "TRF-004";
}
