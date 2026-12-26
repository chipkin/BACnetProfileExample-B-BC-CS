// SPDX-License-Identifier: CC0-1.0
// Public-domain example code (CC0) - see LICENSE. The CAS BACnet Stack itself is
// a separate, commercially licensed product and is not covered by CC0.
// =============================================================================
// BACnet Profile Example - B-BC (BACnet Building Controller) - C#
//
// This example shows how to implement the BACnet "B-BC" device profile (ANSI/ASHRAE
// 135-2024, Annex L.4.1) with the CAS BACnet Stack for .NET, the package
// `Chipkin.CASBACnetStack`. A building controller reads other devices, raises alarms,
// runs schedules, keeps trend logs, follows the site's time and can be backed up.
//
// Read B-SS (a sensor) and B-ASC (outputs) of this series first: they explain the
// inputs and outputs that this example adds in a few lines.
//
// TWO LAYERS OF THE PACKAGE. `Device` handles the network, the inputs, outputs and
// values, and reading other devices. For everything else - alarms, schedules, logs,
// files - this file calls `Stack`, the whole CAS BACnet Stack function by function:
//
//     device.OnStackThread(() => Stack.BACnetStack_...)  call it; it throws on failure
//     device.Serve(object, property, value)              answer a property of such an object
//
// The device:
//
//     Device 389005          "Chipkin Example B-BC"
//     Analog Input 1, Binary Input 1, Multi-State Input 1      Bronze, Emerald, Hot Pink
//     Analog Output 1, Binary Output 1, Multi-State Output 1   Chartreuse, Fuchsia, Indigo
//     Analog Value 1         "Diamond"  the humidity it READS FROM ANOTHER DEVICE, 389002
//     Notification Class 1   "Crimson"  who is told when Diamond leaves 10..90 %
//     Schedule 1             "Saffron"  commands Chartreuse here and Analog Output 1 of 389002
//     Calendar 1             "Cream"    the holidays, on which Saffron does something else
//     Trend Log 1            "Lilac"    records Bronze, and says when it has new records
//     Trend Log Multiple 1   "Magenta"  records Bronze, Diamond and Chartreuse together
//     File 1                 "Ivory"    what a backup reads and a restore writes
//     Network Port 1         "Vermilion"
//
// Any other B-SS or B-SA example of the series can play device 389002: start it with
// --deviceID 389002 on another computer (or see tests/ for one computer).
//
// Keys: h = help, q = quit, up/down = change the Analog Input by +/-1.1.
// Options: dotnet run -c Release -- --help
// =============================================================================
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using CASBACnetStackExample;
using Chipkin.BACnet;
using P = Chipkin.BACnet.PropertyIdentifier;
using Stack = CASBACnetStack.CASBACnetStackAdapter;

namespace BACnetProfileExampleBBCCS
{
    internal static class Program
    {
        // -----------------------------------------------------------------------------
        // 1. Configuration: CHANGE ALL OF THIS BEFORE YOU SHIP
        //
        // Clients read everything in this block, and every discovery tool shows it to the
        // operator. Left as it is, your product announces itself as a Chipkin demo.
        // The full checklist for a new device:
        //   https://bacnetstack.com/documentation/getting-started/new-device-checklist/
        // -----------------------------------------------------------------------------
        private const string APP_NAME = "BACnet B-BC (Building Controller) Example - C#";
        private const string APP_VERSION = "1.0.0";

        // The device instance and name must both be unique on the whole BACnet internetwork,
        // so they must be configurable per unit: here with --deviceID and --deviceName.
        private const uint DEVICE_INSTANCE = 389005;
        private const string DEVICE_NAME = "Chipkin Example B-BC";

        // Your BACnet Vendor Identifier. 389 is Chipkin's: request your own (free) at
        // https://bacnet.org/assigned-vendor-ids/ and change VENDOR_NAME to match it.
        private const ushort VENDOR_IDENTIFIER = 389;
        private const string VENDOR_NAME = "Chipkin Automation Systems";
        private const string MODEL_NAME = "CAS BACnet Stack Example - B-BC";
        private const string DEVICE_DESCRIPTION =
            "Chipkin CAS BACnet Stack example - B-BC (Building Controller) profile. Reads another device, alarms on what it " +
            "reads, and has a schedule, a calendar, trend logs, time synchronisation, backup and restore.";

        // What a management station must send with DeviceCommunicationControl and ReinitializeDevice. Everyone can read
        // this default here, so give every unit its own with --dcc-password.
        private const string DEFAULT_DCC_PASSWORD = "example";

        private static readonly string[] STATES = { "On", "Off", "Auto" };

        // Diamond's alarm limits, in percent. It returns to normal when it is DEADBAND inside them.
        private const float LOW_LIMIT = 10, HIGH_LIMIT = 90, DEADBAND = 2;

        // The other device: this controller reads its Analog Input 1 (a humidity sensor) once a
        // second, and Saffron commands its Analog Output 1.
        private const uint PEER_INSTANCE = 389002;

        // Saffron's values, and the priority it commands at: below an operator's manual override.
        private const float SCHEDULE_DEFAULT = 20, SCHEDULE_OCCUPIED = 75, SCHEDULE_HOLIDAY = 5;
        private const byte SCHEDULE_PRIORITY = 8;

        private const uint LOG_SIZE = 200;         // records each log keeps
        private const uint LOG_INTERVAL = 100;     // hundredths of a second between two records
        private const uint LOG_NOTIFY_EVERY = 30;  // Lilac reports after this many new records
        private const int FILE_MAXIMUM = 4096;     // octets that Ivory can hold

        // Numbers of the BACnet standard that `Stack` takes as they are.
        private static readonly Dictionary<string, uint> SERVICES = new Dictionary<string, uint>
        {
            ["AcknowledgeAlarm"] = 0, ["ConfirmedEventNotification"] = 2, ["AtomicReadFile"] = 6, ["AtomicWriteFile"] = 7,
            ["ReinitializeDevice"] = 20, ["UnconfirmedEventNotification"] = 29, ["TimeSynchronization"] = 32, ["ReadRange"] = 35,
            ["UTCTimeSynchronization"] = 36, ["GetEventInformation"] = 39
        };
        private static readonly Dictionary<string, uint> COV_SERVICES = new Dictionary<string, uint>
        {
            ["ConfirmedCOVNotification"] = 1, ["SubscribeCOV"] = 5, ["UnconfirmedCOVNotification"] = 28, ["SubscribeCOVProperty"] = 38
        };
        private const ushort ANALOG_INPUT = 0, ANALOG_OUTPUT = 1, ANALOG_VALUE = 2, CALENDAR = 6, DEVICE = 8, FILE = 10,
            NOTIFICATION_CLASS = 15, SCHEDULE = 17, TREND_LOG = 20, TREND_LOG_MULTIPLE = 27;
        private const byte NOTIFY_ALARM = 0, NOTIFY_EVENT = 1;
        private const byte FILE_ACCESS_STREAM = 1;
        private const byte DATATYPE_REAL = 4;
        private const byte ANY = 255;              // "any" in a date or a time

        // -----------------------------------------------------------------------------
        // 2. The device's clock (DM-TS-B, DM-UTC-B)
        //
        // A management station sets it with TimeSynchronization. The schedule, the calendar,
        // the logs and the time stamps of alarms all follow it. This example keeps the
        // difference to the computer's clock; a product would set its real-time clock.
        // -----------------------------------------------------------------------------
        private sealed class Clock
        {
            private TimeSpan offset = TimeSpan.Zero;

            public DateTime UtcNow => DateTime.UtcNow + offset;

            public DateTime Now => UtcNow.ToLocalTime();

            /// <summary>Minutes from local standard time to UTC: positive west of Greenwich. Summer time is not in it.</summary>
            public static int UtcOffset => -(int)TimeZoneInfo.Local.BaseUtcOffset.TotalMinutes;

            public bool SummerTime => TimeZoneInfo.Local.IsDaylightSavingTime(Now);

            /// <summary>The stack calls this with the new local time, for both synchronisation services.</summary>
            public bool Set(uint instance, byte year, byte month, byte day, byte weekday, byte hour, byte minute, byte second, byte hundredths)
            {
                DateTime wanted;
                try
                {
                    wanted = new DateTime(1900 + year, month, day, hour, minute, second, DateTimeKind.Local);
                }
                catch (ArgumentOutOfRangeException) // a field is "any", or there is no such date
                {
                    Console.WriteLine("TimeSynchronization: ignored, it has no complete date and time");
                    return false;
                }
                offset = wanted.ToUniversalTime() - DateTime.UtcNow;
                Console.WriteLine($"TimeSynchronization: the device's clock is now {wanted:yyyy-MM-dd HH:mm:ss}");
                return true;
            }
        }

        // -----------------------------------------------------------------------------
        // 3. The file, backup and restore (DM-BR-B)
        //
        // A management station reads Ivory for a backup and writes it for a restore. Here it is
        // a piece of memory: a product keeps its configuration in it, and loads it in
        // CompleteRestore(). The stack calls these functions on its own thread. No exception
        // may leave them, and they must return at once.
        // -----------------------------------------------------------------------------
        private sealed class ConfigurationFile
        {
            private readonly Clock clock;
            private byte[] data = new byte[0];

            public bool Archive { get; set; }

            public DateTime Modified { get; private set; }

            public uint Size => (uint)data.Length;

            public ConfigurationFile(Clock clock)
            {
                this.clock = clock;
                Modified = clock.Now;
            }

            private void Changed()
            {
                Archive = false; // it has not been backed up since
                Modified = clock.Now;
            }

            public unsafe bool Read(uint instance, uint file, uint start, uint count, byte* part, uint* length, uint maximum, bool* endOfFile, uint* errorCode)
            {
                int from = (int)Math.Min(start, Size);
                int size = (int)Math.Min(Math.Min(count, maximum), Size - from);
                Marshal.Copy(data, from, (IntPtr)part, size);
                *length = (uint)size;
                *endOfFile = from + size >= data.Length;
                return true;
            }

            public unsafe bool Write(uint instance, uint file, int start, byte* part, uint length, int* writtenAt, uint* errorCode)
            {
                if (start == -1) // append
                    start = data.Length;
                if (start + (long)length > FILE_MAXIMUM)
                    return false;
                if (start + length > data.Length)
                    Array.Resize(ref data, start + (int)length);
                Marshal.Copy((IntPtr)part, data, start, (int)length);
                Changed();
                *writtenAt = start;
                return true;
            }

            /// <summary>A client writes File_Size: cut the file, or extend it with zeros.</summary>
            public void SetSize(object size)
            {
                uint wanted = Convert.ToUInt32(size);
                if (wanted > FILE_MAXIMUM)
                    throw new WriteRefusedException(ErrorCode.ValueOutOfRange);
                Array.Resize(ref data, (int)wanted);
                Changed();
            }

            public bool PrepareBackup(uint instance) => Say($"Backup: Ivory has {Size} octets");

            public bool CompleteBackup(uint instance) => Say("Backup: finished");

            public bool PrepareRestore(uint instance) => Say("Restore: ready");

            public bool CompleteRestore(uint instance, bool aborted) => Say($"Restore: {(aborted ? "aborted" : "finished")}, Ivory has {Size} octets");

            private static bool Say(string text)
            {
                Console.WriteLine(text);
                return true;
            }
        }

        // -----------------------------------------------------------------------------
        // 4. The controller: the device and its objects
        // -----------------------------------------------------------------------------
        private sealed unsafe class Controller
        {
            private readonly Device device;
            private readonly uint instance;
            private readonly byte[] password;
            private readonly Clock clock = new Clock();
            private readonly ConfigurationFile file;

            // The stack keeps only the address of a callback: keep each one alive here.
            private readonly List<Delegate> callbacks = new List<Delegate>();

            private AnalogPoint diamond;

            public AnalogPoint Bronze { get; private set; }

            public ManualResetEventSlim Restart { get; } = new ManualResetEventSlim();

            public Controller(Device device, string password)
            {
                this.device = device;
                this.password = Encoding.UTF8.GetBytes(password);
                instance = device.Instance;
                file = new ConfigurationFile(clock);
                AddPoints();
                AddCallbacks();
                AddAlarm();
                AddScheduleAndCalendar();
                AddFile();
                AddLogs();
                foreach (uint service in SERVICES.Values)
                    Call(() => Stack.BACnetStack_SetServiceEnabled(instance, service, true));
                foreach (uint service in COV_SERVICES.Values) // Device has them; a B-BC does not need them, a product may keep them
                    Call(() => Stack.BACnetStack_SetServiceEnabled(instance, service, false));
            }

            /// <summary>Calls one stack function. It throws StackException, with the reason, when the stack refuses.</summary>
            private void Call(Func<bool> function) => device.OnStackThread(function);

            private void Name(ushort objectType, string name) => device.Serve(((ObjectType)objectType, 1), P.ObjectName, name);

            private void AddPoints()
            {
                Bronze = device.AddAnalogInput(1, "Bronze", EngineeringUnits.DegreesCelsius, 21.5);
                device.AddBinaryInput(1, "Emerald");
                device.AddMultiStateInput(1, "Hot Pink", STATES);
                device.AddAnalogOutput(1, "Chartreuse", EngineeringUnits.DegreesCelsius, 20.0, onChange: ShowChange);
                device.AddBinaryOutput(1, "Fuchsia", onChange: ShowChange);
                device.AddMultiStateOutput(1, "Indigo", STATES, onChange: ShowChange);
                diamond = device.AddAnalogValue(1, "Diamond", EngineeringUnits.Percent, 50.0);
                device.Serve((ObjectType.NetworkPort, 1), P.ObjectName, "Vermilion");
            }

            private static void ShowChange<T>(Point<T> point, T value) => Console.WriteLine($"{point.Name} is now {value}");

            /// <summary>What the stack asks this application, beyond what Device answers. Register before enabling the services.</summary>
            private void AddCallbacks()
            {
                T Keep<T>(T callback) where T : Delegate
                {
                    callbacks.Add(callback);
                    return callback;
                }

                var getTime = Keep<Stack.FPCallbackGetSystemTime>(() => new DateTimeOffset(clock.UtcNow).ToUnixTimeSeconds());
                var setTime = Keep<Stack.FPCallbackSetSystemTime>(clock.Set);
                var acknowledge = Keep<Stack.FPCallbackAcknowledgeAlarm>(AcknowledgeAlarm);
                var reinitialize = Keep<Stack.FPCallbackReinitializeDevice>(Reinitialize);
                var read = Keep<Stack.FPCallbackReadFile>(file.Read);
                var write = Keep<Stack.FPCallbackWriteFile>(file.Write);
                var prepareBackup = Keep<Stack.FPCallbackPrepareBackup>(file.PrepareBackup);
                var completeBackup = Keep<Stack.FPCallbackCompleteBackup>(file.CompleteBackup);
                var prepareRestore = Keep<Stack.FPCallbackPrepareRestore>(file.PrepareRestore);
                var completeRestore = Keep<Stack.FPCallbackCompleteRestore>(file.CompleteRestore);
                device.OnStackThread(() =>
                {
                    Stack.BACnetStack_RegisterCallbackGetSystemTime(getTime);
                    Stack.BACnetStack_RegisterCallbackSetSystemTime(setTime);
                    Stack.BACnetStack_RegisterCallbackAcknowledgeAlarm(acknowledge);
                    Stack.BACnetStack_RegisterCallbackReinitializeDevice(reinitialize);
                    Stack.BACnetStack_RegisterCallbackReadFile(read);
                    Stack.BACnetStack_RegisterCallbackWriteFile(write);
                    Stack.BACnetStack_RegisterCallbackPrepareBackup(prepareBackup);
                    Stack.BACnetStack_RegisterCallbackCompleteBackup(completeBackup);
                    Stack.BACnetStack_RegisterCallbackPrepareRestore(prepareRestore);
                    Stack.BACnetStack_RegisterCallbackCompleteRestore(completeRestore);
                });
                Call(() => Stack.BACnetStack_SetPropertyEnabled(instance, DEVICE, instance, (uint)P.LocalDate, true));
                Call(() => Stack.BACnetStack_SetPropertyEnabled(instance, DEVICE, instance, (uint)P.LocalTime, true));
                Call(() => Stack.BACnetStack_SetPropertyEnabled(instance, DEVICE, instance, (uint)P.UtcOffset, true));
                Call(() => Stack.BACnetStack_SetPropertyEnabled(instance, DEVICE, instance, (uint)P.DaylightSavingsStatus, true));
                device.Serve((ObjectType.Device, instance), P.LocalDate, () => clock.Now);
                device.Serve((ObjectType.Device, instance), P.LocalTime, () => clock.Now);
                // The stack makes local time from these two: for time stamps, logs, schedules and UTCTimeSynchronization.
                device.Serve((ObjectType.Device, instance), P.UtcOffset, () => Clock.UtcOffset);
                device.Serve((ObjectType.Device, instance), P.DaylightSavingsStatus, () => clock.SummerTime);
            }

            /// <summary>An operator has seen an alarm. The stack keeps the acknowledgement; this only says whether there is such an alarm.</summary>
            private static bool AcknowledgeAlarm(uint instance, uint process, ushort objectType, uint objectInstance, ushort state,
                byte eventYear, byte eventMonth, byte eventDay, byte eventWeekday, byte eventHour, byte eventMinute, byte eventSecond, byte eventHundredths,
                byte* source, uint sourceLength, byte sourceEncoding, bool isTime, bool isSequenceNumber, bool isDateTime,
                byte year, byte month, byte day, byte weekday, byte hour, byte minute, byte second, byte hundredths, ushort sequenceNumber, uint* errorCode)
            {
                if (objectType != ANALOG_VALUE || objectInstance != 1)
                {
                    *errorCode = (uint)ErrorCode.ValueOutOfRange;
                    return false;
                }
                Console.WriteLine("AcknowledgeAlarm: Diamond");
                return true;
            }

            /// <summary>ReinitializeDevice: restart (0 and 1), backup and restore (2 to 6), activate changes (7).</summary>
            private bool Reinitialize(uint instance, uint state, byte* given, uint length, uint* errorCode)
            {
                if (!CryptographicOperations.FixedTimeEquals(new ReadOnlySpan<byte>(given, (int)length), password))
                {
                    *errorCode = (uint)ErrorCode.PasswordFailure;
                    return false;
                }
                if (state <= 1)
                    Restart.Set(); // Run() restarts, after this has been answered
                return true; // the stack does the rest of backup and restore
            }

            // --- Alarms (AE-N-I-B, AE-ACK-B, AE-INFO-B, AE-CRL-B) --------------------
            /// <summary>Diamond outside LOW_LIMIT..HIGH_LIMIT is an alarm, which goes to the recipients in Crimson.</summary>
            private void AddAlarm()
            {
                const byte toOffnormal = 100, toFault = 50, toNormal = 200; // priorities: 0 is the most urgent, 255 the least
                Call(() => Stack.BACnetStack_AddNotificationClassObject(instance, 1, toOffnormal, toFault, toNormal, true, false, true));
                Name(NOTIFICATION_CLASS, "Crimson");
                // The first recipient: everyone on this network, every day, at any time. An operator can write others.
                const byte everyDay = 0x7F;
                const uint process = 1;
                const bool confirmed = false;
                // Network 0 and no address: a broadcast on this network.
                Call(() => Stack.BACnetStack_AddRecipientToNotificationClass(instance, 1, everyDay, 0, 0, 0, 0, 23, 59, 59, 99, process, confirmed,
                    true, true, true, false, 0, true, 0, null, 0));
                Call(() => Stack.BACnetStack_SetPropertyWritable(instance, NOTIFICATION_CLASS, 1, (uint)P.RecipientList, true));
                Call(() => Stack.BACnetStack_SetAlarmsAndEventsForObjectEnabled(instance, ANALOG_VALUE, 1, 1, NOTIFY_ALARM, true, false, true, true, true));
                const uint delay = 0; // seconds that Diamond must be outside before it is an alarm
                Call(() => Stack.BACnetStack_SetIntrinsicOutOfRangeAlgorithm(instance, ANALOG_VALUE, 1, LOW_LIMIT, HIGH_LIMIT, DEADBAND,
                    true, true, delay, false, 0, true));
                // Nothing has been read yet. Set this after the alarm: the stack then sees the fault, and Event_State follows.
                diamond.Reliability = Reliability.CommunicationFailure;
            }

            // --- Schedule and calendar (SCHED-E-B) -----------------------------------
            private void AddScheduleAndCalendar()
            {
                // Cream: a list of dates. 25 December of every year; clients can write others.
                const byte everyYear = 0;
                Call(() => Stack.BACnetStack_AddObject(instance, CALENDAR, 1));
                Call(() => Stack.BACnetStack_AddCalendarObject(instance, 1));
                Name(CALENDAR, "Cream");
                Call(() => Stack.BACnetStack_AddCalendarDateEntry(instance, 1, everyYear, 12, 25, ANY));
                Call(() => Stack.BACnetStack_SetPropertyWritable(instance, CALENDAR, 1, (uint)P.DateList, true));

                // Saffron: SCHEDULE_DEFAULT, from Monday 08:00 SCHEDULE_OCCUPIED, on Cream's dates SCHEDULE_HOLIDAY.
                Call(() => Stack.BACnetStack_AddObject(instance, SCHEDULE, 1));
                Call(() => Stack.BACnetStack_AddScheduleObject(instance, 1));
                Name(SCHEDULE, "Saffron");
                device.Serve((ObjectType.Schedule, 1), P.OutOfService, false);
                device.Serve((ObjectType.Schedule, 1), P.Reliability, Reliability.NoFaultDetected);
                foreach (uint commandedDevice in new[] { instance, PEER_INSTANCE }) // the stack finds the other device by itself
                    Call(() => Stack.BACnetStack_AddScheduleObjectPropertyReference(instance, 1, commandedDevice, ANALOG_OUTPUT, 1, (uint)P.PresentValue, false, 0));
                Call(() => Stack.BACnetStack_SetSchedulePriorityForWriting(instance, 1, SCHEDULE_PRIORITY));
                Call(() => Stack.BACnetStack_SetScheduleDefault(instance, 1, DATATYPE_REAL, 0, SCHEDULE_DEFAULT));
                Call(() => Stack.BACnetStack_SetScheduleEffectivePeriod(instance, 1, everyYear, 1, 1, everyYear, 12, 31));
                const byte monday = 0, highest = 1;
                Call(() => Stack.BACnetStack_AddScheduleWeeklyTimeValue(instance, 1, monday, 8, 0, 0, 0, DATATYPE_REAL, 0, SCHEDULE_OCCUPIED));
                uint exception = 0;
                Call(() =>
                {
                    uint index;
                    bool added = Stack.BACnetStack_AddScheduleExceptionEventWithCalendarReference(instance, 1, 1, highest, &index);
                    exception = index;
                    return added;
                });
                Call(() => Stack.BACnetStack_AddScheduleExceptionTimeValue(instance, 1, exception, 0, 0, 0, 0, DATATYPE_REAL, 0, SCHEDULE_HOLIDAY));
            }

            // --- The file (DM-BR-B) --------------------------------------------------
            private void AddFile()
            {
                ObjectId ivory = (ObjectType.File, 1);
                Call(() => Stack.BACnetStack_AddFileObject(instance, 1, true, true, FILE_ACCESS_STREAM));
                Name(FILE, "Ivory");
                device.Serve(ivory, P.FileType, "application/octet-stream");
                device.Serve(ivory, P.ReadOnly, false);
                device.Serve(ivory, P.ModificationDate, () => file.Modified);
                device.Serve(ivory, P.FileSize, () => file.Size, file.SetSize);
                device.Serve(ivory, P.Archive, () => file.Archive, value => file.Archive = Convert.ToBoolean(value));
                Call(() => Stack.BACnetStack_SetPropertyWritable(instance, FILE, 1, (uint)P.Archive, true));
                const ushort secondsToPrepare = 5, abandonedAfter = 120;
                Call(() => Stack.BACnetStack_SetBackupAndRestoreEnabled(instance, secondsToPrepare, secondsToPrepare, secondsToPrepare, abandonedAfter, true));
            }

            // --- Trend logs (T-VMT-I-B, T-ATR-B) -------------------------------------
            private void AddLogs()
            {
                // Lilac records Bronze for ten minutes from now. Set the time before the interval.
                Call(() => Stack.BACnetStack_AddTrendLogObject(instance, 1, ANALOG_INPUT, 1, (uint)P.PresentValue, false, 0, LOG_SIZE, false, 0));
                Name(TREND_LOG, "Lilac");
                DateTime start = clock.Now, stop = start.AddMinutes(10);
                Call(() => Stack.BACnetStack_SetTrendLogStartStopTime(instance, TREND_LOG, 1,
                    (byte)start.Hour, (byte)start.Minute, (byte)start.Second, 0, (byte)(start.Year - 1900), (byte)start.Month, (byte)start.Day, ANY,
                    (byte)stop.Hour, (byte)stop.Minute, (byte)stop.Second, 0, (byte)(stop.Year - 1900), (byte)stop.Month, (byte)stop.Day, ANY));
                // It tells Crimson's recipients after every LOG_NOTIFY_EVERY records, so that they can fetch them with ReadRange.
                Call(() => Stack.BACnetStack_SetAlarmsAndEventsForObjectEnabled(instance, TREND_LOG, 1, 1, NOTIFY_EVENT, true, false, true, true, true));
                Call(() => Stack.BACnetStack_SetIntrinsicBufferReadyAlgorithm(instance, TREND_LOG, 1, LOG_NOTIFY_EVERY, 0, true));
                // Start logging last: a record written before the line above would shift the count of the notifications.
                Call(() => Stack.BACnetStack_SetTrendLogTypeToPolled(instance, TREND_LOG, 1, true, false, LOG_INTERVAL));

                // Magenta records three values together.
                Call(() => Stack.BACnetStack_AddTrendLogMultipleObject(instance, 1, LOG_SIZE));
                Name(TREND_LOG_MULTIPLE, "Magenta");
                foreach (ushort logged in new[] { ANALOG_INPUT, ANALOG_VALUE, ANALOG_OUTPUT })
                    Call(() => Stack.BACnetStack_AddLoggedObjectToTrendLogMultiple(instance, 1, logged, 1, (uint)P.PresentValue, false, 0, false, 0));
                Call(() => Stack.BACnetStack_SetTrendLogTypeToPolled(instance, TREND_LOG_MULTIPLE, 1, true, false, LOG_INTERVAL));
            }

            // -------------------------------------------------------------------------
            // 5. Reading the other device (DS-RP-A, DS-RPM-A)
            //
            // On a thread of its own, because a read waits for the answer. Diamond keeps the last
            // good value, and its Reliability says whether that can still be trusted.
            // -------------------------------------------------------------------------
            public void ReadPeer()
            {
                ObjectId humidity = (ObjectType.AnalogInput, 1);
                for (int polls = 1; !Restart.IsSet; polls++)
                {
                    using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(1)); // the longest wait for the other device
                    try
                    {
                        if (polls % 2 == 1) // both ways, to show them; a product needs only the second
                        {
                            double value = device.ReadAsync<double>(PEER_INSTANCE, humidity, cancellationToken: limit.Token).GetAwaiter().GetResult();
                            if (diamond.Reliability != Reliability.UnreliableOther)
                                SetDiamond(value, Reliability.NoFaultDetected);
                        }
                        else
                        {
                            IReadOnlyList<object> answers = device.ReadManyAsync(PEER_INSTANCE, new[]
                            {
                                new PropertyReference(humidity, P.PresentValue), new PropertyReference(humidity, P.StatusFlags)
                            }, cancellationToken: limit.Token).GetAwaiter().GetResult();
                            if (answers[0] is BACnetException problem)
                                throw problem;
                            if (new StatusFlags(answers[1] as bool[]).Fault) // the other device distrusts its own sensor
                                SetDiamond(diamond.Value, Reliability.UnreliableOther);
                            else
                                SetDiamond(Convert.ToDouble(answers[0]), Reliability.NoFaultDetected);
                        }
                    }
                    catch (Exception problem) when (problem is RequestTimeoutException || problem is OperationCanceledException) // not found, or silent
                    {
                        SetDiamond(diamond.Value, Reliability.CommunicationFailure);
                    }
                    catch (DeviceClosedException)
                    {
                        return;
                    }
                    catch (BACnetException error) // it answered, and has no value
                    {
                        Console.WriteLine("PEER: " + error.Message);
                        SetDiamond(diamond.Value, Reliability.UnreliableOther);
                    }
                    if (!device.Wait(TimeSpan.FromSeconds(1)))
                        return;
                }
            }

            private void SetDiamond(double value, Reliability reliability)
            {
                if (reliability != diamond.Reliability)
                    Console.WriteLine($"PEER: device {PEER_INSTANCE}: {reliability}; Diamond = {value:0.00}");
                diamond.Update(value, reliability);
            }
        }

        // -----------------------------------------------------------------------------
        // 6. Main(): read the options, create the device, and restart it when it is told to
        // -----------------------------------------------------------------------------
        private static int Main(string[] args)
        {
            if (CASExampleHelper.HandleHelpAndVersionArgs(args, APP_NAME, APP_VERSION, showDeviceNameCliOption: true))
                return 0;
            CASExampleHelper.PrintVersion(APP_NAME, APP_VERSION);

            uint instance = CASExampleHelper.ParseDeviceIdArg(args, DEVICE_INSTANCE);
            string name = CASExampleHelper.ParseDeviceNameArg(args, DEVICE_NAME);
            var options = new DeviceOptions
            {
                VendorName = VENDOR_NAME,
                ModelName = MODEL_NAME,
                Description = DEVICE_DESCRIPTION,
                SoftwareVersion = APP_VERSION,
                Address = CASExampleHelper.ParseTextArg(args, "--address", null),
                Port = CASExampleHelper.ParsePortArg(args, 47808),
                Password = CASExampleHelper.ParseTextArg(args, "--dcc-password", DEFAULT_DCC_PASSWORD),
                RequestRetries = 1
            };
            if (options.Password == DEFAULT_DCC_PASSWORD)
                Console.WriteLine("Warning: the password is the example's default, which everyone can read. Set your own with --dcc-password.");
            Console.WriteLine("FYI: DeviceCommunicationControl and ReinitializeDevice: each requires a password (--dcc-password).");

            try
            {
                while (Run(instance, name, options))
                    Console.WriteLine("ReinitializeDevice: restarting");
            }
            catch (Exception error) when (error is TransportException || error is ArgumentException)
            {
                Console.Error.WriteLine("Error: " + error.Message); // the port is in use, or an option is wrong; the text says which
                return 1;
            }
            Console.WriteLine("Goodbye.");
            return 0;
        }

        /// <summary>Runs the device until it is told to stop (returns false) or to restart (returns true).</summary>
        private static bool Run(uint instance, string name, DeviceOptions options)
        {
            using var device = new Device(instance, name, VENDOR_IDENTIFIER, options); // leaves the network at the end, whatever happens
            var controller = new Controller(device, options.Password);
            new Thread(controller.ReadPeer) { IsBackground = true }.Start();
            Console.WriteLine($"Device {device.Instance} (\"{device.Name}\") ready on {device.Address}. Press h for help, q to quit.");
            while (device.Wait(TimeSpan.FromSeconds(0.2))) // false: Ctrl+C
            {
                if (controller.Restart.IsSet)
                {
                    device.Wait(TimeSpan.FromSeconds(0.5)); // let the answer to ReinitializeDevice leave first
                    return true;
                }
                CASExampleHelper.KeyCommand key = CASExampleHelper.PollKey();
                if (key == CASExampleHelper.KeyCommand.Quit)
                    break;
                if (key == CASExampleHelper.KeyCommand.Help)
                    CASExampleHelper.PrintHelp(APP_NAME, APP_VERSION);
                else if (key == CASExampleHelper.KeyCommand.ArrowUp || key == CASExampleHelper.KeyCommand.ArrowDown)
                {
                    controller.Bronze.Value += key == CASExampleHelper.KeyCommand.ArrowUp ? 1.1 : -1.1;
                    Console.WriteLine($"Analog Input 1 (Bronze) = {controller.Bronze.Value:0.0}");
                }
            }
            return false;
        }
    }
}
