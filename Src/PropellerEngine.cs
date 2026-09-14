using System.Diagnostics;
using RT.PropellerApi;
using RT.Servers;
using RT.Util;
using RT.Util.ExtensionMethods;
using RT.Util.Threading;

namespace RT.Propeller
{
    sealed class PropellerEngine : PeriodicMultiple
    {
        public PropellerSettings CurrentSettings { get; private set; }

        private readonly Lock _lockObject = new();
        private string _settingsPath;
        private bool _settingsSavedByModule = false;
        private DateTime _settingsLastChangedTime = DateTime.MinValue;
        private HttpServer _server;
        private LoggerBase _log;
        private HashSet<PropellerAssemblyLoadContext> _activeModules = [];
        private readonly HashSet<PropellerAssemblyLoadContext> _inactiveModules = [];

        private bool reinitialize()
        {
            // If we are already initialized and the settings file hasn’t changed, we don’t need to do anything.
            var firstRunEver = _server == null;
            if (_server != null && File.GetLastWriteTimeUtc(_settingsPath) <= _settingsLastChangedTime)
                return false;

            // This may load *and re-write* the settings file...
            var newSettings = PropellerUtil.LoadSettings(_settingsPath, firstRunEver ? new ConsoleLogger() : _log, firstRunEver);
            // ... so remember the file date/time stamp *after* the writing
            _settingsLastChangedTime = File.GetLastWriteTimeUtc(_settingsPath);

            _log = PropellerUtil.GetLogger(true, newSettings.LogFilePattern, newSettings.LogVerbosity);
            _log.Info(firstRunEver ? $"Initializing Propeller v{FileVersionInfo.GetVersionInfo(typeof(IPropellerModule).Assembly.Location).FileVersion}" : "Reinitializing Propeller");

            PropellerUtil.WarnInvalidCertificates(newSettings, _log);

            // If either port number or the bind-to address have changed, stop and restart the server’s listener.
            var startListening = false;

            if (_server == null || CurrentSettings == null ||
                !CurrentSettings.ServerOptions.Endpoints.Values.SequenceEqual(newSettings.ServerOptions.Endpoints.Values))
            {
                var removed = CurrentSettings == null ? [] : CurrentSettings.ServerOptions.Endpoints.Values.Except(newSettings.ServerOptions.Endpoints.Values).ToArray();
                var added = CurrentSettings == null ? newSettings.ServerOptions.Endpoints.Values.ToArray() : newSettings.ServerOptions.Endpoints.Values.Except(CurrentSettings.ServerOptions.Endpoints.Values).ToArray();
                if (_server == null || removed.Length > 0 || added.Length > 0)
                {
                    if (removed.Length > 0)
                        _log.Info("Disabling {0}".Fmt(removed.Select(ep => "HTTP{0} on port {1}".Fmt(ep.Secure ? "S" : null, ep.Port)).JoinString(", ", lastSeparator: " and ")));
                    if (added.Length > 0)
                        _log.Info("Enabling {0}".Fmt(added.Select(ep => "HTTP{0} on port {1}".Fmt(ep.Secure ? "S" : null, ep.Port)).JoinString(", ", lastSeparator: " and ")));

                    if (_server == null)
                        _server = new HttpServer
                        {
                            Options = newSettings.ServerOptions,
                            ErrorHandler = errorHandler,
                            ResponseExceptionHandler = responseExceptionHandler
                        };
                    else
                        _server.StopListening();
                    startListening = true;
                }
            }

            CurrentSettings = newSettings;

            // Create a new instance of all the modules
            var newModules = new HashSet<PropellerAssemblyLoadContext>();
            foreach (var module in newSettings.Modules)
                if (!module.Disabled)
                {
                    _log.Info("Initializing module: " + module.ModuleName);
                    try
                    {
                        var inf = new PropellerAssemblyLoadContext(_log, newSettings, module, new SettingsSaver(s =>
                        {
                            module.Settings = s;
                            _settingsSavedByModule = true;
                        }));
                        newModules.Add(inf);
                    }
                    catch (Exception e)
                    {
                        _log.Error("Failed to initialize module {0}:".Fmt(module.ModuleName));
                        _log.Exception(e);
                    }
                }

            // Switcheroo!
            lock (_lockObject)
            {
                _log.Info("AssemblyLoadContext Switcheroo");
                _inactiveModules.AddRange(_activeModules);
                _activeModules = newModules;
                _server.Options = newSettings.ServerOptions;
                _server.Handler = createResolver().Handle;
                _server.Log = PropellerUtil.GetLogger(newSettings.HttpAccessLogToConsole, newSettings.HttpAccessLogFilePattern, newSettings.HttpAccessLogVerbosity);
                if (startListening)
                    _server.StartListening();
            }

            // Delete any remaining temp folders no longer in use
            HashSet<string> tempFoldersInUse;
            lock (_lockObject)
                tempFoldersInUse = _activeModules.Concat(_inactiveModules).Select(ad => ad.TempPathUsed).ToHashSet();
            foreach (var tempFolder in Directory.EnumerateDirectories(CurrentSettings.TempFolder ?? Path.GetTempPath(), "propeller-tmp-*"))
            {
                if (tempFoldersInUse.Contains(tempFolder))
                    continue;
                try { Directory.Delete(tempFolder, recursive: true); }
                catch { }
            }

            return true;
        }

        private void responseExceptionHandler(HttpRequest req, Exception exception, HttpResponse resp)
        {
            lock (_log)
            {
                if (req != null && resp != null)
                {
                    // Exceptions that happened in website code
                    _log.Error("Error in response for request {0}, status code {1}:".Fmt(req.Url.ToFull(), (int) resp.Status));
                    PropellerUtil.LogException(1, _log, exception);
                }
                else
                {
                    // Exceptions that happened in server code
                    PropellerUtil.LogException(5, _log, exception);
                }
            }
        }

        private HttpResponse errorHandler(HttpRequest req, Exception exception)
        {
            if (exception is HttpException httpExc)
                _log.Info(5, $"Request {req.Url.ToFull()} failure code {(int) httpExc.StatusCode}.");
            else
            {
                lock (_log)
                {
                    _log.Error("Error in handler for request {0}:".Fmt(req.Url.ToFull()));
                    PropellerUtil.LogException(1, _log, exception);
                }
            }
            throw exception;
        }

        private UrlResolver createResolver()
        {
            lock (_lockObject)
                return new UrlResolver(_activeModules.SelectMany(inf => inf.UrlMappings));
        }

        private void checkSettingsChanges()
        {
            try
            {
                // ① If the server settings have changed, reinitialize everything.
                if (reinitialize())
                    return;

                // ② If a module rewrote its settings, save the settings file.
                if (_settingsSavedByModule)
                {
                    _log.Debug("A module saved the settings.");
                    try
                    {
                        lock (_lockObject)
                            CurrentSettings.Save(_settingsPath);
                    }
                    catch (Exception e)
                    {
                        _log.Error("Error saving Propeller settings:");
                        PropellerUtil.LogException(1, _log, e);
                    }
                    _settingsSavedByModule = false;
                    _settingsLastChangedTime = File.GetLastWriteTimeUtc(_settingsPath);
                }

                // ③ If any module wants to reinitialize, do it
                PropellerAssemblyLoadContext[] actives;
                lock (_lockObject)
                    actives = _activeModules.ToArray();
                foreach (var active in actives)
                {
                    if (!active.MustReinitialize)   // this adds a log message if it returns true
                        continue;
                    _log.Info("Module says it must reinitialize: {0} ({1})".Fmt(active.ModuleSettings.ModuleName, active.GetHashCode()));
                    var newModule = new PropellerAssemblyLoadContext(_log, CurrentSettings, active.ModuleSettings, active.Saver);
                    lock (_lockObject)
                    {
                        _inactiveModules.Add(active);
                        _activeModules.Remove(active);
                        _activeModules.Add(newModule);
                        _server.Handler = createResolver().Handle;
                        _log.Info(" --- {0} replaced with {1}, {0} shutting down".Fmt(active.GetHashCode(), newModule.GetHashCode()));
                        active.Module.Shutdown();
                    }
                }

                // ④ Try to clean up as many inactive AssemblyLoadContexts as possible
                PropellerAssemblyLoadContext[] inactives;
                lock (_lockObject)
                    inactives = _inactiveModules.ToArray();
                foreach (var inactive in inactives)
                {
                    // Ask the module if it has active connections; if this throws, it’s in a broken state anyway, so unload it by force.
                    bool disposeAllowed;
                    try { disposeAllowed = !inactive.HasActiveConnections; }
                    catch { disposeAllowed = true; }

                    if (disposeAllowed)
                    {
                        _log.Info("Disposing inactive module: {0} ({1})".Fmt(inactive.ModuleSettings.ModuleName, inactive.GetHashCode()));
                        lock (_lockObject)
                            _inactiveModules.Remove(inactive);
                        try { inactive.Dispose(); }
                        catch { }
                    }
                    else
                        _log.Info(5, "Inactive module still has active connections: {0} ({1})".Fmt(inactive.ModuleSettings.ModuleName, inactive.GetHashCode()));
                }
            }
            catch (Exception e)
            {
                PropellerUtil.LogException(1, _log, e);
            }
        }

        public override void Start(bool backgroundThread = false)
        {
            Start(null, backgroundThread);
        }

        public void Start(string settingsPath, bool backgroundThread = false)
        {
            _settingsPath = settingsPath;

            // Do one reinitialization outside of the periodic schedule so that if the first initialization fails, the service doesn’t start
            try
            {
                reinitialize();
            }
            catch (Exception e)
            {
                PropellerUtil.LogException(1, _log ?? new ConsoleLogger(), e);
                throw;
            }

            // Now start the periodic checking that might trigger reinitialization
            base.Start(backgroundThread);
        }

        public override bool Shutdown(bool waitForExit)
        {
            if (!base.Shutdown(true))
                return false;
            _log?.Info("Propeller shutting down.");
            if (_server != null)
            {
                _server.StopListening();
                if (!_server.ShutdownComplete.WaitOne(TimeSpan.FromSeconds(5)))
                    _server.StopListening(brutal: true, blocking: true);
            }
            foreach (var domain in _activeModules.Concat(_inactiveModules))
            {
                domain.Module.Shutdown();
                domain.Dispose();
            }
            return true;
        }

        protected override TimeSpan FirstInterval => TimeSpan.Zero;

        public PropellerEngine()
        {
#if DEBUG
            var checkInterval = TimeSpan.FromSeconds(1);
#else
            var checkInterval = TimeSpan.FromSeconds(10);
#endif

            Tasks =
            [
                new Task { Action = logHeartbeat, MinInterval = TimeSpan.FromMinutes(5) },
                new Task { Action = checkSettingsChanges, MinInterval = checkInterval },
            ];
        }

        private void logHeartbeat()
        {
            _log.Debug("Heartbeat");
        }
    }
}
