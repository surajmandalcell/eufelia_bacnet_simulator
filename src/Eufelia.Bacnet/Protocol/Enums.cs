namespace Eufelia.Core.Protocol;

/// <summary>BACnet object types used in object identifiers.</summary>
public enum ObjectType : ushort
{
    AnalogInput = 0, AnalogOutput = 1, AnalogValue = 2, BinaryInput = 3, BinaryOutput = 4, BinaryValue = 5,
    Calendar = 6, Command = 7, Device = 8, EventEnrollment = 9, File = 10, Group = 11, Loop = 12,
    MultiStateInput = 13, MultiStateOutput = 14, NotificationClass = 15, Program = 16, Schedule = 17,
    Averaging = 18, MultiStateValue = 19, TrendLog = 20, Accumulator = 23, NetworkPort = 56,
}

/// <summary>Property numbers for reads and writes.</summary>
public enum PropertyId : uint
{
    AckedTransitions = 0, ActiveText = 4, All = 8, ApduTimeout = 11, ApplicationSoftwareVersion = 12, CovIncrement = 22,
    DateList = 23, Description = 28, DeviceAddressBinding = 30, EffectivePeriod = 32, EventEnable = 35, EventState = 36, ExceptionSchedule = 38, FirmwareRevision = 44, InactiveText = 46,
    HighLimit = 45, ListOfObjectPropertyReferences = 54, LocalDate = 56, LocalTime = 57, Location = 58, LowLimit = 59, MaxApduLengthAccepted = 62, MaxInfoFrames = 63, MaxMaster = 64, MaxPresValue = 65,
    MinPresValue = 69, ModelName = 70, NumberOfApduRetries = 73, NumberOfStates = 74, ObjectIdentifier = 75,
    ObjectList = 76, ObjectName = 77, ObjectType = 79, Optional = 80, OutOfService = 81, Polarity = 84,
    PresentValue = 85, PriorityArray = 87, PriorityForWriting = 88, ProtocolObjectTypesSupported = 96, ProtocolServicesSupported = 97,
    ProtocolVersion = 98, Reliability = 103, RelinquishDefault = 104, Required = 105, SegmentationSupported = 107,
    StateText = 110, StatusFlags = 111, SystemStatus = 112, Units = 117, VendorIdentifier = 120, VendorName = 121,
    WeeklySchedule = 123, BufferSize = 126, LogBuffer = 131, LogDeviceObjectProperty = 132, LogEnable = 133, LogInterval = 134,
    RecordCount = 141, StartTime = 142, StopTime = 143, StopWhenFull = 144, TotalRecordCount = 145,
    ProtocolRevision = 139, ActiveCovSubscriptions = 152, DatabaseRevision = 155, ScheduleDefault = 174, LoggingType = 197,
}

/// <summary>Engineering unit codes reported by analog points.</summary>
public enum Units : uint
{
    KilowattHours = 19, Hertz = 27, PercentRelativeHumidity = 29, WattsPerSquareMeter = 35, Kilowatts = 48,
    Pascals = 53, DegreesCelsius = 62, CubicMeters = 80, LitersPerSecond = 87, NoUnits = 95, Percent = 98,
    CubicMetersPerHour = 135,
}

/// <summary>Application services that require a reply.</summary>
public enum ConfirmedService : byte
{
    AcknowledgeAlarm = 0, ConfirmedCovNotification = 1, ConfirmedEventNotification = 2, GetAlarmSummary = 3, SubscribeCov = 5,
    AtomicReadFile = 6, AtomicWriteFile = 7, AddListElement = 8, RemoveListElement = 9, CreateObject = 10, DeleteObject = 11,
    ReadProperty = 12, ReadPropertyMultiple = 14,
    WriteProperty = 15, WritePropertyMultiple = 16, DeviceCommunicationControl = 17, ReinitializeDevice = 20,
    ReadRange = 26, GetEventInformation = 29,
}

/// <summary>Application services sent without acknowledgments.</summary>
public enum UnconfirmedService : byte
{
    IAm = 0, IHave = 1, UnconfirmedCovNotification = 2, UnconfirmedEventNotification = 3,
    TimeSynchronization = 6, WhoHas = 7, WhoIs = 8, UtcTimeSynchronization = 9,
}

/// <summary>Application protocol data unit types encoded in the upper nibble.</summary>
public enum PduType : byte
{
    ConfirmedRequest = 0, UnconfirmedRequest = 1, SimpleAck = 2, ComplexAck = 3,
    SegmentAck = 4, Error = 5, Reject = 6, Abort = 7,
}

/// <summary>Alarm state of an object. Values of 2 and more need attention.</summary>
public enum EventState : uint { Normal = 0, Fault = 1, OffNormal = 2, HighLimit = 3, LowLimit = 4, LifeSafetyAlarm = 5 }

/// <summary>Categories of BACnet service errors.</summary>
public enum ErrorClass : uint { Device = 0, Object = 1, Property = 2, Resources = 3, Security = 4, Services = 5 }

/// <summary>Reasons for service failures within each error class.</summary>
public enum ErrorCode : uint
{
    Other = 0, InvalidDataType = 9, NoSpaceToWriteProperty = 20, ReadAccessDenied = 27, UnknownObject = 31, UnknownProperty = 32,
    ValueOutOfRange = 37, WriteAccessDenied = 40, InvalidArrayIndex = 42, CovSubscriptionFailed = 43,
    OptionalFunctionalityNotSupported = 45, PropertyIsNotAnArray = 50,
}

/// <summary>Reasons for rejecting application requests.</summary>
public enum RejectReason : byte
{
    Other = 0, BufferOverflow = 1, InconsistentParameters = 2, InvalidParameterDataType = 3, InvalidTag = 4,
    MissingRequiredParameter = 5, ParameterOutOfRange = 6, TooManyArguments = 7, UndefinedEnumeration = 8,
    UnrecognizedService = 9,
}

/// <summary>Reasons for ending incomplete transactions.</summary>
public enum AbortReason : byte { Other = 0, BufferOverflow = 1, InvalidApduInThisState = 2, SegmentationNotSupported = 4 }

/// <summary>BACnet/IP virtual link control function codes.</summary>
public enum BvlcFunction : byte
{
    Result = 0x00, WriteBroadcastDistributionTable = 0x01, ReadBroadcastDistributionTable = 0x02,
    ReadBroadcastDistributionTableAck = 0x03, ForwardedNpdu = 0x04, RegisterForeignDevice = 0x05,
    ReadForeignDeviceTable = 0x06, ReadForeignDeviceTableAck = 0x07, DeleteForeignDeviceTableEntry = 0x08,
    DistributeBroadcastToNetwork = 0x09, OriginalUnicastNpdu = 0x0A, OriginalBroadcastNpdu = 0x0B,
}

/// <summary>Network layer messages for routing and discovery.</summary>
public enum NetworkMessage : byte
{
    WhoIsRouterToNetwork = 0x00, IAmRouterToNetwork = 0x01, RejectMessageToNetwork = 0x03,
    WhatIsNetworkNumber = 0x12, NetworkNumberIs = 0x13,
}

/// <summary>A malformed or truncated BACnet frame.</summary>
public sealed class BacnetDecodeException(string message) : Exception(message);

/// <summary>A BACnet Error, Reject or Abort returned by a device, or raised while serving a request.</summary>
public sealed class BacnetErrorException : Exception
{
    public ErrorClass Class { get; }
    public ErrorCode Code { get; }
    public RejectReason? Reject { get; }
    public AbortReason? Abort { get; }

    public BacnetErrorException(ErrorClass errorClass, ErrorCode code) : base($"BACnet error: {errorClass} / {code}")
        => (Class, Code) = (errorClass, code);

    public BacnetErrorException(RejectReason reason) : base($"BACnet reject: {reason}") => Reject = reason;

    public BacnetErrorException(AbortReason reason) : base($"BACnet abort: {reason}") => Abort = reason;
}
