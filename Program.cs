using Newtonsoft.Json;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Windows.Data.Xml.Dom;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;
using Windows.Storage.Streams;
using Windows.UI.Notifications;

namespace Timeular
{

    public class JsonConfig
    {
        // Zoho OAuth2 (Self Client from https://api-console.zoho.com) - see README
        public string client_id;
        public string client_secret;
        public string refresh_token;
        // data-center specific base URLs (.com / .eu / .in / .com.au / .jp ...)
        public string accounts_url = "https://accounts.zoho.com";
        public string projects_api_url = "https://projectsapi.zoho.com/api/v3";
        public string portal_id;
        // your Zoho Projects user id (zpuid) - time logs are recorded for this user
        public string owner_zpuid;
        // "timelog" (default) or "timer"
        public string tracking_mode = ZohoTimeTracker.ModeTimelog;
        // "Billable" or "Non Billable"
        public string bill_status = "Billable";
        public int min_duration_seconds = 60;
        public double max_duration_hours = 8;
        // index 0 = resting in base (null), 1..8 = die sides
        public SideConfig[] sides;
        public string start_script;
        public string stop_script;

        /// <summary>Returns a description of the first problem found, or null if the config is usable.</summary>
        public string Validate()
        {
            if (IsPlaceholder(client_id)) return "client_id is missing";
            if (IsPlaceholder(client_secret)) return "client_secret is missing";
            if (IsPlaceholder(refresh_token)) return "refresh_token is missing";
            if (IsPlaceholder(portal_id)) return "portal_id is missing";
            if (IsPlaceholder(owner_zpuid)) return "owner_zpuid is missing";
            if (IsPlaceholder(accounts_url) || IsPlaceholder(projects_api_url)) return "accounts_url / projects_api_url is missing";
            if (tracking_mode != ZohoTimeTracker.ModeTimelog && tracking_mode != ZohoTimeTracker.ModeTimer)
                return "tracking_mode must be \"timelog\" or \"timer\"";
            if (bill_status != "Billable" && bill_status != "Non Billable")
                return "bill_status must be \"Billable\" or \"Non Billable\"";
            if (sides == null || !sides.Any(s => s != null && s.IsMapped)) return "no side is mapped to a Zoho task";
            for (int i = 0; i < sides.Length; i++)
            {
                if (sides[i] == null) continue;
                bool hasProject = !string.IsNullOrWhiteSpace(sides[i].project_id);
                bool hasTask = !string.IsNullOrWhiteSpace(sides[i].task_id);
                if ((hasProject && IsPlaceholder(sides[i].project_id)) || (hasTask && IsPlaceholder(sides[i].task_id)))
                    return "side " + i + " still contains a placeholder project_id/task_id";
                if (hasProject != hasTask)
                    return "side " + i + " needs both project_id and task_id (or neither)";
            }
            return null;
        }

        private static bool IsPlaceholder(string value)
        {
            return string.IsNullOrWhiteSpace(value) || value.StartsWith("YOUR_", StringComparison.OrdinalIgnoreCase);
        }
    }

    internal class Program
    {

        [DllImport("User32.dll", CallingConvention = CallingConvention.StdCall, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ShowWindow([In] IntPtr hWnd, [In] int nCmdShow);
        private static readonly string ORIENTATION_SERVICE = "c7e70010-c847-11e6-8175-8c89a55d403c";
        private static readonly string ORIENTATION_CHARACTERISTICS = "c7e70012-c847-11e6-8175-8c89a55d403c";

        private static readonly string BATTERY_SERVICE = "0000180f-0000-1000-8000-00805f9b34fb";
        private static readonly string BATTERY_LEVEL_CHARACTERISTICS = "00002a19-0000-1000-8000-00805f9b34fb";

        private static int orientation = 0;
        private static Boolean found = false;
        private static Boolean connected = false;
        private static DeviceInformation device;
        private static BluetoothLEDevice bleDevice;

        // time tracking backend (Zoho Projects); all backend logic lives behind this interface
        private static ITimeTracker tracker;
        private static string startScript;
        private static string stopScript;
        private static string scriptPath;

        static async Task Main()
        {
            // quit if this program is already running (e.g. a toast message was clicked)
            if (System.Diagnostics.Process.GetProcessesByName(System.IO.Path.GetFileNameWithoutExtension(System.Reflection.Assembly.GetEntryAssembly().Location)).Count() > 1) return;

            // using SpecialFolder.Personal since it's easier to find than ApplicationFolder
            string configPath = System.Environment.GetFolderPath(System.Environment.SpecialFolder.Personal);
            scriptPath = configPath;
            Log.Init(configPath);
            string fileName = "timeular.json";
            string templateFileName = "timeular.sample.json";
            string configFileName = Path.Combine(configPath, fileName);

            // check if config file exists
            if (File.Exists(configFileName))
            {
                JsonConfig settings = null;
                string problem;
                try
                {
                    string jsonString = File.ReadAllText(configFileName);
                    settings = JsonConvert.DeserializeObject<JsonConfig>(jsonString);
                    problem = settings == null ? "the file is empty" : settings.Validate();
                }
                catch (JsonException e)
                {
                    problem = "the file is not valid JSON: " + e.Message;
                }
                if (problem != null)
                {
                    Console.WriteLine("Please edit the the config file: " + configFileName);
                    Console.WriteLine("Problem: " + problem);
                    Console.ReadKey();
                    Environment.Exit(1);
                }
                startScript = settings.start_script;
                stopScript = settings.stop_script;
                tracker = ZohoTimeTracker.Create(new ZohoTrackerOptions
                {
                    ClientId = settings.client_id.Trim(),
                    ClientSecret = settings.client_secret.Trim(),
                    RefreshToken = settings.refresh_token.Trim(),
                    AccountsUrl = settings.accounts_url.Trim(),
                    ProjectsApiUrl = settings.projects_api_url.Trim(),
                    PortalId = settings.portal_id.Trim(),
                    OwnerZpuid = settings.owner_zpuid.Trim(),
                    TrackingMode = settings.tracking_mode,
                    BillStatus = settings.bill_status,
                    MinDurationSeconds = settings.min_duration_seconds,
                    MaxDurationHours = settings.max_duration_hours,
                    Sides = settings.sides,
                    DataDirectory = configPath,
                }, ShowMessage);
            }
            // copy template config file otherwise
            else
            {
                Directory.SetCurrentDirectory(AppDomain.CurrentDomain.BaseDirectory);
                File.Copy(templateFileName, configFileName);
                Console.WriteLine("Please edit the the config file: " + configFileName);
                Console.ReadKey();
                Environment.Exit(1);
            }

            // Initialize what's the state in the time tracking application
            // (restores an open time segment / adopts a running Zoho timer, validates the side mapping)
            try
            {
                orientation = await tracker.InitializeAsync();
            }
            catch (Exception e)
            {
                Log.Error("Could not initialise Zoho time tracking", e);
                ShowMessage("Timeular ERROR", "Could not initialise Zoho time tracking!!!");
            }

            // Prepare the BLE watcher
            string[] requestedProperties = { "System.Devices.Aep.DeviceAddress", "System.Devices.Aep.IsConnected" };
            DeviceWatcher deviceWatcher = DeviceInformation.CreateWatcher(
                                BluetoothLEDevice.GetDeviceSelectorFromPairingState(false),
                                requestedProperties,
                                DeviceInformationKind.AssociationEndpoint);

            // Register event handlers before starting the watcher.
            // Added, Updated and Removed are required to get all nearby devices
            deviceWatcher.Added += DeviceWatcher_Added;
            deviceWatcher.Updated += DeviceWatcher_Updated;
            deviceWatcher.Removed += DeviceWatcher_Removed;

            // minimize the console window to the task bar
            IntPtr handle = Process.GetCurrentProcess().MainWindowHandle;
            ShowWindow(handle, 6);

            GattCharacteristicsResult res;

            // main loop
            while (true)
            {
                // wait for keypress if connected
                //  or search otherwise
                if (!connected)
                {
                    device = null;
                    found = false;
                    // Start the watcher until Timeular device has been found
                    deviceWatcher.Start();
                    while (!found)
                    {
                        Console.WriteLine("Scanning ...");
                        // sleep if no device was found (gets populated by "DeviceWatcher_Added" event handler)
                        if (device == null)
                        {
                            Thread.Sleep(1000);
                        }
                        else
                        {
                            // try to connect
                            bleDevice = await BluetoothLEDevice.FromIdAsync(device.Id);

                            // register connection status changed event
                            bleDevice.ConnectionStatusChanged += BleDevice_ConnectionStatusChanged;

                            // try to read specific Gatt service uuid (ORIENTATION_SERVICE)
                            GattDeviceServicesResult result = await bleDevice.GetGattServicesForUuidAsync(new Guid(ORIENTATION_SERVICE));
                            if (result.Status == GattCommunicationStatus.Success)
                            {
                                Console.WriteLine("Found Orientation Service");
                                // try to read specific Gatt charactreistic uuid (ORIENTATION_CHARACTERISTICS)
                                res = await result.Services[0].GetCharacteristicsForUuidAsync(new Guid(ORIENTATION_CHARACTERISTICS));
                                if (res.Status == GattCommunicationStatus.Success)
                                {
                                    Console.WriteLine("Found Orientation Characteristics");
                                    // read current characteristics value (current orientation) as start position of the tracker
                                    GattReadResult r = await res.Characteristics[0].ReadValueAsync();
                                    if (r.Status == GattCommunicationStatus.Success)
                                    {
                                        var reader = DataReader.FromBuffer(r.Value);
                                        int curr_orientation = reader.ReadByte();

                                        // register for Indicate/Notify of that characteristic
                                        GattCommunicationStatus status = await res.Characteristics[0].WriteClientCharacteristicConfigurationDescriptorAsync(GattClientCharacteristicConfigurationDescriptorValue.Indicate);
                                        if (status == GattCommunicationStatus.Success)
                                        {
                                            // Stop the watcher
                                            deviceWatcher.Stop();
                                            // set varables to exit while loop
                                            found = true;
                                            connected = true;

                                            // register handler for orientation changed event
                                            res.Characteristics[0].ValueChanged += OrientationCharacteristic_ValueChanged;
                                            Console.WriteLine("Subscribed to Orientation Changes");

                                            // "orientation" is the state of the time tracking application
                                            // "curr_orientation" is the initial position of the tracker device
                                            CheckOrientationChanged(curr_orientation, orientation);
                                            Console.WriteLine("Press any key to exit");
                                        }
                                        else
                                        {
                                            // disconnect the device and start over by searching
                                            Console.WriteLine("Error subscribing to device indication: " + result.Status.ToString());
                                            bleDevice.ConnectionStatusChanged -= BleDevice_ConnectionStatusChanged;
                                            bleDevice.Dispose();
                                            device = null;
                                        }
                                    }
                                    else
                                    {
                                        // disconnect the device and start over by searching
                                        Console.WriteLine("Error reading orientation characteristic's value: " + result.Status.ToString());
                                        bleDevice.ConnectionStatusChanged -= BleDevice_ConnectionStatusChanged;
                                        bleDevice.Dispose();
                                        device = null;
                                    }
                                }
                            }
                            else
                            {
                                // disconnect the device and start over by searching
                                Console.WriteLine("Error getting device services: " + result.Status.ToString());
                                bleDevice.ConnectionStatusChanged -= BleDevice_ConnectionStatusChanged;
                                bleDevice.Dispose();
                                device = null;
                            }
                        }
                    }
                }
                else
                {
                    // main loop waiting for keypress to exit
                    Thread.Sleep(10000);
                    if (Console.KeyAvailable) break;
                }
            }
            bleDevice.ConnectionStatusChanged -= BleDevice_ConnectionStatusChanged;
            bleDevice.Dispose();
        }

        private static void BleDevice_ConnectionStatusChanged(BluetoothLEDevice sender, object args)
        {
            // once the connection status changed event fires, change the "connected" variable => handled in Main thread
            if (sender != null)
            {
                if (sender.ConnectionStatus == BluetoothConnectionStatus.Connected)
                    connected = true;
                else
                    connected = false;
                Console.WriteLine("Connected: " + connected);
            }
        }
        private static void DeviceWatcher_Added(DeviceWatcher sender, DeviceInformation args)
        {
            // this event is triggered once a new BLE device has been found
            if (args.Name.Contains("Timeular"))
            {
                // if the name contains the string "Timeular", the "device" variable gets set => continue in Main thread
                Console.WriteLine("Connecting to " + args.Name);
                device = args;
            }
        }
        private static void DeviceWatcher_Updated(DeviceWatcher sender, DeviceInformationUpdate args)
        {
            Debug.WriteLine($"Device updated: {args.Id}");
        }

        private static void DeviceWatcher_Removed(DeviceWatcher sender, DeviceInformationUpdate args)
        {
            Debug.WriteLine($"Device removed: {args.Id}");
        }
        private static void OrientationCharacteristic_ValueChanged(GattCharacteristic sender, GattValueChangedEventArgs args)
        {
            int old_orientation = orientation;
            var reader = DataReader.FromBuffer(args.CharacteristicValue);
            orientation = reader.ReadByte();
            CheckOrientationChanged(orientation, old_orientation);
        }

        private static async Task CheckBatteryLevel()
        {
            // try to read battery level
            GattDeviceServicesResult result = await bleDevice.GetGattServicesForUuidAsync(new Guid(BATTERY_SERVICE));
            if (result.Status == GattCommunicationStatus.Success)
            {
                GattCharacteristicsResult res = await result.Services[0].GetCharacteristicsForUuidAsync(new Guid(BATTERY_LEVEL_CHARACTERISTICS));
                if (res.Status == GattCommunicationStatus.Success)
                {
                    // read current characteristics value (current battery level)
                    GattReadResult r = await res.Characteristics[0].ReadValueAsync();
                    if (r.Status == GattCommunicationStatus.Success)
                    {
                        var reader = DataReader.FromBuffer(r.Value);
                        int batteryLevel = reader.ReadByte();
                        Console.WriteLine("Battery level: " + batteryLevel.ToString() + "%");
                        if (batteryLevel <= 40 ) ShowMessage("Timeular WARNING", "Battery Level low: " + batteryLevel.ToString() + "% !!!");
                    }
                    else Console.WriteLine("Error reading battery level: " + r.Status.ToString());
                }
                else Console.WriteLine("Error reading battery characteristic's value: " + res.Status.ToString());
            }
            else Console.WriteLine("Error getting battery service: " + result.Status.ToString());
        }

        private static async void CheckOrientationChanged(int current_orientation, int old_orientation)
        {
            // remember when the flip happened before awaiting anything (battery read, network)
            DateTime flippedAt = DateTime.Now;
            await CheckBatteryLevel();
            if (current_orientation != old_orientation)
            {
                // the tracker decides: sides 1..8 mapped => track, 1..8 unmapped / base => stop tracking
                SideChange change;
                try
                {
                    change = await tracker.OnSideChangedAsync(current_orientation, flippedAt);
                }
                catch (Exception e)
                {
                    Log.Error("Updating Zoho time tracking for side " + current_orientation + " failed", e);
                    ShowMessage("Timeular ERROR", "Could not update Zoho time tracking!!!");
                    return;
                }

                // run optional external scripts: stop (if something was tracked), then start
                if (change.StoppedPrevious) RunScript(stopScript);
                if (change.Kind == SideKind.Mapped)
                {
                    // passing the task (PROJECT_ID.TASK_ID) as first argument
                    if (change.Started) RunScript(startScript, change.Side.project_id + "." + change.Side.task_id);
                }
                else if (change.Kind == SideKind.Unmapped)
                {
                    ShowMessage("Timeular", "No task assigned to side: " + current_orientation.ToString());
                }
                else
                {
                    // tracker device is at its base, whatever got tracked by the application has been stopped
                    ShowMessage("Timeular", "Not tracking. Tracker is in its base.");
                }
            }
            else
            {
                // the device confirms the side we were already tracking (e.g. after a restart or reconnect)
                tracker.ConfirmSide(current_orientation);
                // tracker is in it's base and application is not tracking anything
                if (current_orientation == 0 || current_orientation == 9)
                    ShowMessage("Timeular", "Not tracking. Flip your tracker to get started!");
                // or GetActiveTimesheet() already posted the current status
                // and the tracker device is in the correct position accordingly
            }
        }
        public static void ShowMessage(string title, string message)
        {
            // XAML string for displaying message in toast window
            // (escaped: Zoho task names may contain characters like '&' that would break the XML)
            string toastXmlString =
            $@"<toast><visual><binding template='ToastGeneric'><text>{System.Security.SecurityElement.Escape(title)}</text><text>{System.Security.SecurityElement.Escape(message)}</text></binding></visual></toast>";

            try
            {
                // create XML from string
                var xmlDoc = new XmlDocument();
                xmlDoc.LoadXml(toastXmlString);
                var toastNotification = new ToastNotification(xmlDoc);

                // display notification
                ToastNotifier toastNotifier = ToastNotificationManager.CreateToastNotifier();
                toastNotifier.Show(toastNotification);
            }
            catch (Exception e)
            {
                // a failing toast must never break time tracking
                Log.Warn("Could not show toast: " + e.Message);
            }
            Console.WriteLine(title + ": " + message);
        }
        private static void RunScript(string scriptName, string arguments = "")
        {
            // scripts are optional - silently skip if not present
            if (scriptName is null || scriptName == "") return;
            string script = Path.Combine(scriptPath, scriptName);
            Console.WriteLine("Script : " + script );
            if (!File.Exists(script)) return;

            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(script, arguments)
                {
                    // WindowStyle is only honored with UseShellExecute in .NET Framework
                    UseShellExecute = true,
                    WindowStyle = ProcessWindowStyle.Hidden,
                    WorkingDirectory = scriptPath
                };
                // don't wait for the script to finish, just release the process handle
                Process.Start(psi)?.Dispose();
                Console.WriteLine("Running " + scriptName + " " + arguments);
            }
            catch (Exception e)
            {
                ShowMessage("Timeular ERROR", "Could not run " + scriptName + "!!!");
                Console.WriteLine("Error :" + e.Message);
            }
        }
    }
}

