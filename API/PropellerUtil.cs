using System;
using System.IO;
using System.Linq;
using RT.Json;
using RT.Serialization;
using RT.Servers;
using RT.Util;
using RT.Util.ExtensionMethods;

namespace RT.PropellerApi
{
    /// <summary>Contains helper methods relating to Propeller.</summary>
    public static class PropellerUtil
    {
        /// <summary>
        ///     Executes a Propeller module in standalone mode (as opposed to being hosted by the Propeller engine).</summary>
        /// <param name="module">
        ///     An instance of the module to be executed.</param>
        /// <param name="settingsPath">
        ///     Path and filename of the Propeller settings file. This file must contain a Propeller configuration containing
        ///     exactly one module configuration.</param>
        /// <param name="propagateExceptions">
        ///     Specifies whether exceptions get propagated to the debugger. Setting this to <c>true</c> will cause exceptions
        ///     to bring down the server, so only do this when debugging.</param>
        public static void RunStandalone(string settingsPath, IPropellerModule module, bool propagateExceptions = false)
        {
            var settings = LoadSettings(settingsPath, new ConsoleLogger(), true);

            if (settings.Modules.Length == 0)
            {
                settings.Modules = Ut.NewArray(new PropellerModuleSettings
                {
                    ModuleName = module.Name,
                    ModuleDll = null,
                    Settings = new JsonDict(),
                    Hooks = Ut.NewArray(new UrlHook(domain: "localhost", protocols: Protocols.All))
                });
            }

            if (settings.Modules.Where(m => !m.Disabled).Count() != 1)
                throw new InvalidOperationException("Propeller Standalone mode can only accept a settings file that has exactly one non-disabled module configuration.");
            var moduleConfig = settings.Modules.First(m => !m.Disabled);

            var log = GetLogger(true, settings.LogFilePattern, settings.LogVerbosity);
            log.Info($"Running Propeller module {module.Name} in standalone mode.");

            WarnInvalidCertificates(settings, log);

            var resolver = new UrlResolver();
            var server = new HttpServer(settings.ServerOptions) { Handler = resolver.Handle, PropagateExceptions = propagateExceptions };
            var pretendPluginPath = PathUtil.AppPathCombine(module.Name + ".dll");

            module.Init(log, moduleConfig.Settings, new SettingsSaver(s =>
            {
                moduleConfig.Settings = s;
                try { settings.Save(settingsPath); }
                catch (Exception e)
                {
                    log.Error("Error saving settings for module {0}:".Fmt(moduleConfig.ModuleName));
                    LogException(1, log, e);
                }
            }));

            if (moduleConfig.Hooks.Length == 0)
                log.Warn("The settings did not configure any UrlHook for the module. It will not be accessible through any URL.");
            else
            {
                foreach (var hook in moduleConfig.Hooks)
                    resolver.Add(new UrlMapping(hook, module.Handle));
                log.Info("Module URLs: " + moduleConfig.Hooks.JoinString("; "));
            }

            log.Info("Starting server on {0}.".Fmt(settings.ServerOptions.Endpoints.Select(ep => "port " + ep.Value.Port + (ep.Value.Secure ? " (HTTPS)" : " (HTTP)")).JoinString(", ")));
            settings.Save(settingsPath);
            server.StartListening(true);
        }

        public static void WarnInvalidCertificates(PropellerSettings settings, LoggerBase log)
        {
            if (settings.ServerOptions.Certificate is { Path: { } certPath } && !File.Exists(certPath))
                log.Warn(@$"Certificate file ""{certPath}"" does not exist.");
            if (settings.ServerOptions.Certificates is { } certDict)
                foreach (var kvp in certDict)
                    if (kvp is { Key: { } host, Value.Path: { } hostCertPath } && !File.Exists(hostCertPath))
                        log.Warn(@$"Certificate file ""{hostCertPath}"" for host ""{host}"" does not exist.");
        }

        /// <summary>
        ///     Loads Propeller settings from the appropriate location. Using this method ensures that settings are loaded in
        ///     exactly the same way and from the same place as the Propeller engine would load them.</summary>
        /// <param name="settingsPath">
        ///     Path and filename of the settings to load.</param>
        /// <param name="log">
        ///     Information about how the settings were loaded is logged here. Must not be <c>null</c>.</param>
        /// <param name="firstRunEver">
        ///     Adjusts the log messages for improved human readability.</param>
        public static PropellerSettings LoadSettings(string settingsPath, LoggerBase log, bool firstRunEver)
        {
            log.Info((firstRunEver ? "Loading settings file: " : "Reloading settings file: ") + settingsPath);

            PropellerSettings settings;

            if (!File.Exists(settingsPath))
            {
                settings = new PropellerSettings();
                try
                {
                    settings.Save(settingsPath);
                    log.Info("Default settings saved to {0}.".Fmt(settingsPath));
                }
                catch (Exception ex)
                {
                    log.Warn("Attempt to save default settings to {0} failed: {1} ({2})".Fmt(settingsPath, ex.Message, ex.GetType().FullName));
                }
            }
            else
            {
                try
                {
                    settings = ClassifyJson.DeserializeFile<PropellerSettings>(settingsPath);
                    try { settings.Save(settingsPath); } catch { }
                }
                catch (Exception e)
                {
                    settings = new PropellerSettings();
                    log.Error("Settings file could not be loaded: {0} ({1}). Using default settings.".Fmt(e.Message, e.GetType().FullName));
                }
            }

            return settings;
        }

        /// <summary>
        ///     Returns a logger in accordance with the specified settings.</summary>
        /// <param name="console">
        ///     If <c>true</c>, the resulting logger will log to the console.</param>
        /// <param name="filePattern">
        ///     If non-<c>null</c>, the resulting logger will log to the specified file. The current date/time can be
        ///     interpolated into the filename using <c>{0:...}</c>, where <c>...</c> is a formatting string for DateTime.</param>
        /// <param name="logVerbosity">
        ///     Configures the verbosity of the resulting logger.</param>
        /// <remarks>
        ///     <para>
        ///         Uses <see cref="ConsoleLogger"/> amd <see cref="FileAppendLogger"/> as appropriate.</para>
        ///     <para>
        ///         If both logging mechanisms are specified, uses a <see cref="MulticastLogger"/> to combine the two.</para></remarks>
        public static LoggerBase GetLogger(bool console, string filePattern, string logVerbosity)
        {
            if (!console && filePattern == null)
                return new NullLogger();

            ConsoleLogger consoleLogger = null;
            if (console)
            {
                consoleLogger = new ConsoleLogger();
                consoleLogger.ConfigureVerbosity(logVerbosity);
                if (filePattern == null)
                    return consoleLogger;
            }

            FileAppendLogger fileLogger = null;
            if (filePattern != null)
            {
                fileLogger = new FileAppendLogger(filePattern, interpolateDate: true, sharingVioWait: TimeSpan.FromSeconds(2));
                fileLogger.ConfigureVerbosity(logVerbosity);
                if (!console)
                    return fileLogger;
            }

            var logger = new MulticastLogger();
            logger.Loggers["file"] = fileLogger;
            logger.Loggers["console"] = consoleLogger;
            logger.ConfigureVerbosity(logVerbosity);
            return logger;
        }

        /// <summary>
        ///     Logs an exception.</summary>
        /// <param name="verbosity">
        ///     Verbosity level for the log message(s).</param>
        /// <param name="log">
        ///     Logger to log the exception to.</param>
        /// <param name="e">
        ///     The exception to log.</param>
        public static void LogException(uint verbosity, LoggerBase log, Exception e)
        {
            lock (log)
            {
                log.Error(verbosity, @"Exception: {0} ({1})".Fmt(e.Message, e.GetType().FullName));
                log.Error(verbosity, e.StackTrace);
                var indent = 0;
                while (e.InnerException != null)
                {
                    indent += 4;
                    e = e.InnerException;
                    log.Error(verbosity, " -- Inner exception: {0} ({1})".Fmt(e.Message, e.GetType().FullName).Indent(indent));
                    log.Error(verbosity, e.StackTrace.NullOr(st => st.Indent(indent)));
                }
            }
        }
    }
}
