using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;
using Vintagestory.API.Common;
using Vintagestory.API.Server;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// Keeps a world's save from being left open when it shuts down.
///
/// The server closes the save database only when its chunk thread stops by itself
/// (<c>ServerThread.ShutDown</c>). If the thread dies on an exception instead, the connection stays
/// open for the rest of the game, and the save can't be opened again: the single player list shows
/// "database is locked" until the game is restarted.
///
/// The server disposes mods during its shutdown phase, before its final save and before it tells
/// the chunk thread to stop, so that thread may still be generating a column with this mod.
/// Releasing the models under it kills it. <see cref="ReleaseAfterChunkThread"/> waits for it.
/// </summary>
public static class SaveDatabaseBackstop
{
    /// <summary>Every instance field, public or not.</summary>
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    /// <summary>The name of the server's chunk thread.</summary>
    private const string ChunkThreadName = "chunkdbthread";

    /// <summary>
    /// The save database's field for its open connection, null once closed: <c>connection</c> from 1.23,
    /// <c>conn</c> before.
    /// </summary>
    private static readonly string[] ConnectionFields = { "connection", "conn" };

    /// <summary>How long to wait for the server to finish its final save and stop.</summary>
    private static readonly TimeSpan ExitWait = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Runs <paramref name="release"/> once the chunk thread has stopped, however long its last column
    /// takes, then closes the save once the server has stopped if the thread died without closing it.
    /// Returns at once; the waiting happens on its own thread. There is no deadline: releasing the
    /// models under a column that is still being built would fail it and stop the game, so a slow
    /// machine would crash on the way out where a fast one did not.
    /// </summary>
    public static void ReleaseAfterChunkThread(ICoreServerAPI api, Action release)
    {
        Thread chunkThread = FindChunkThread(api);
        ILogger logger = api.Logger;
        var watcher = new Thread(() =>
        {
            // Nothing here may throw: an exception on this thread would take the whole game down.
            try
            {
                WaitFor(chunkThread);
                try { release(); }
                catch (Exception e) { Log(logger, l => l.Warning("[{0}] Shutting down: {1}", Core.DiffusionPaths.ModId, e)); }

                // The final save runs after mods are disposed, so only once the server has stopped is
                // its connection done with. Never closed under a thread that is still running.
                var clock = Stopwatch.StartNew();
                while (api.Server.CurrentRunPhase < EnumServerRunPhase.Exit && clock.Elapsed < ExitWait) Thread.Sleep(200);
                if (api.Server.CurrentRunPhase < EnumServerRunPhase.Exit || chunkThread is { IsAlive: true }) return;
                CloseIfLeftOpen(api, logger);
            }
            catch (Exception e)
            {
                Log(logger, l => l.Warning("[{0}] Shutdown watcher: {1}", Core.DiffusionPaths.ModId, e.Message));
            }
        }) { IsBackground = true, Name = "TerrainDiffusion shutdown" };
        watcher.Start();
    }

    /// <summary>
    /// Waits for the chunk thread to stop. A thread that was never started has nothing to wait for;
    /// Join would throw on it.
    /// </summary>
    private static void WaitFor(Thread chunkThread)
    {
        if (chunkThread == null || (chunkThread.ThreadState & System.Threading.ThreadState.Unstarted) != 0) return;
        try
        {
            chunkThread.Join();
        }
        catch (ThreadStateException)
        {
            // Not started after all, or already gone.
        }
    }

    /// <summary>The server's chunk thread, or null when it has none.</summary>
    private static Thread FindChunkThread(ICoreServerAPI api) =>
        (Field(api.World, "Serverthreads") as IEnumerable<Thread>)?.FirstOrDefault(t => t.Name == ChunkThreadName);

    /// <summary>
    /// Closes the save database if the chunk thread stopped without closing it, logging either way.
    /// </summary>
    private static void CloseIfLeftOpen(ICoreServerAPI api, ILogger logger)
    {
        try
        {
            object saveSystem = (Field(api.World, "Systems") as Array)?.Cast<object>()
                .FirstOrDefault(s => s?.GetType().Name == "ServerSystemLoadAndSaveGame");
            object database = Field(Field(saveSystem, "chunkthread"), "gameDatabase");
            if (database == null) return;
            if (!HasField(database, ConnectionFields))
            {
                Log(logger, l => l.Warning("[{0}] Could not check whether the save was left open: the game's save " +
                    "database no longer has the connection field this looks for.", Core.DiffusionPaths.ModId));
                return;
            }
            if (ConnectionFields.All(name => Field(database, name) == null))
            {
                Log(logger, l => l.VerboseDebug("[{0}] The save was closed normally.", Core.DiffusionPaths.ModId));
                return;
            }

            database.GetType().GetMethod("Dispose", Any, Type.EmptyTypes)?.Invoke(database, null);
            Log(logger, l => l.Notification("[{0}] The chunk thread stopped without closing the save; closed it, " +
                "so the world can be opened again without restarting the game.", Core.DiffusionPaths.ModId));
        }
        catch (Exception e)
        {
            Log(logger, l => l.Warning("[{0}] Could not check whether the save was left open: {1}", Core.DiffusionPaths.ModId, e.Message));
        }
    }

    /// <summary>
    /// Reads a field by name from <paramref name="instance"/>'s type or a base type; null when missing.
    /// </summary>
    private static object Field(object instance, string name) => FindField(instance, name)?.GetValue(instance);

    /// <summary>Whether <paramref name="instance"/> has a field of any of these names, whatever it holds.</summary>
    private static bool HasField(object instance, IEnumerable<string> names) =>
        names.Any(name => FindField(instance, name) != null);

    /// <summary>The field of this name on <paramref name="instance"/>'s type or a base type; null when missing.</summary>
    private static FieldInfo FindField(object instance, string name)
    {
        for (Type type = instance?.GetType(); type != null; type = type.BaseType)
        {
            FieldInfo field = type.GetField(name, Any | BindingFlags.DeclaredOnly);
            if (field != null) return field;
        }
        return null;
    }

    /// <summary>Logs through <paramref name="logger"/>, ignoring a logger that has already closed.</summary>
    private static void Log(ILogger logger, Action<ILogger> write)
    {
        try { write(logger); }
        catch (Exception) { /* The server's logger closes with it. */ }
    }
}
