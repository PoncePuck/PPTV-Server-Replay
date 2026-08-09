using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;

namespace PuckReplayMod
{
    // The game hardcodes 30609 for a practice session (ServerManagerController.Event_OnPlayClickPractice)
    // and nothing on the way in checks that the port can actually be bound: ServerManager.StartListener
    // only hands the address to UnityTransport -- it even logs "Started UDP listener" without binding
    // anything -- so a reserved or occupied port does not surface until UnityTransport.ServerBindAndListen
    // runs, after a backend authentication round trip. Watching a replay should not depend on one
    // specific port being free (Hyper-V, WSL and Docker all reserve blocks covering 30609 on a default
    // install), so playback picks a port it has just proven bindable.
    internal static class ReplaySessionPortPicker
    {
        // Tried first, so a machine where the practice port works behaves exactly as before.
        internal const ushort DefaultPracticePort = 30609;

        // Deterministic candidates, deliberately below the Windows UDP dynamic range (verified on a
        // dev machine as the default 49152-65535, even where the TCP range had been widened to start
        // at 1024). The gameplay bind is UDP, so staying out of that pool keeps the chosen port out
        // of the set the OS hands to outbound sockets -- which matters because the game does not bind
        // until a backend round trip after this probe, and nothing can hold the port in between.
        private static readonly ushort[] CandidateBasePorts = { 40001, 41001, 42001, 43001, 45001, 47001, 48001, 27101 };
        private const int CandidateSpan = 8;

        private const int EphemeralProbeAttempts = 8;

        // Always returns a port. If probing finds nothing -- or cannot run at all, because every
        // failure here is swallowed -- the answer is the port the game would have used anyway, so this
        // can never be worse than the behaviour it replaces.
        internal static ushort PickPort()
        {
            // The practice port wins whenever UDP is free, even if TCP is not: a TCP clash only costs
            // the server-browser preview listener, and TCPServer.Start catches its own bind failure.
            // Requiring both here would push a machine where the practice port works onto some other
            // port, for instance while the previous replay's TCP listener is still winding down.
            if (IsUdpBindable(DefaultPracticePort))
            {
                WarnIfTcpBusy(DefaultPracticePort);
                return DefaultPracticePort;
            }

            List<ushort> candidates = BuildCandidates();
            for (int i = 0; i < candidates.Count; i++)
            {
                if (IsBindable(candidates[i], SocketType.Dgram, ProtocolType.Udp) &&
                    IsBindable(candidates[i], SocketType.Stream, ProtocolType.Tcp))
                {
                    return candidates[i];
                }
            }

            for (int i = 0; i < candidates.Count; i++)
            {
                if (IsUdpBindable(candidates[i]))
                {
                    WarnIfTcpBusy(candidates[i]);
                    return candidates[i];
                }
            }

            // Every static candidate is reserved or taken. Ask the OS for a port it knows is usable,
            // accepting that it comes from the outbound pool because the alternative is no playback.
            HashSet<ushort> tried = new HashSet<ushort>();
            for (int i = 0; i < EphemeralProbeAttempts; i++)
            {
                ushort candidate;
                if (!TryGetEphemeralUdpPort(out candidate) || !tried.Add(candidate))
                {
                    continue;
                }

                if (IsUdpBindable(candidate))
                {
                    ReplayModLog.Warning("No static port was available for the local replay session; using " +
                        "dynamic-range port " + candidate + ", which another process may claim first.");
                    return candidate;
                }
            }

            ReplayModLog.Warning("Could not prove any port bindable for the local replay session; " +
                "falling back to the game's practice port " + DefaultPracticePort + ".");
            return DefaultPracticePort;
        }

        private static void WarnIfTcpBusy(ushort port)
        {
            if (!IsBindable(port, SocketType.Stream, ProtocolType.Tcp))
            {
                ReplayModLog.Warning("Replay session port " + port + " is free for UDP but not TCP; " +
                    "the server-browser preview listener will not start for this session.");
            }
        }

        private static bool IsUdpBindable(ushort port)
        {
            return IsBindable(port, SocketType.Dgram, ProtocolType.Udp);
        }

        private static List<ushort> BuildCandidates()
        {
            List<ushort> candidates = new List<ushort>(1 + (CandidateBasePorts.Length * CandidateSpan));
            candidates.Add(DefaultPracticePort);
            for (int i = 0; i < CandidateBasePorts.Length; i++)
            {
                for (int offset = 0; offset < CandidateSpan; offset++)
                {
                    candidates.Add((ushort)(CandidateBasePorts[i] + offset));
                }
            }

            return candidates;
        }

        private static bool IsBindable(ushort port, SocketType socketType, ProtocolType protocolType)
        {
            Socket socket = null;
            try
            {
                // A plain bind, matching what UnityTransport.ServerBindAndListen does. Setting
                // ExclusiveAddressUse here would make the probe stricter than the thing it predicts:
                // it fails against an incumbent holding the port with SO_REUSEADDR, where the game's
                // own bind would have succeeded.
                socket = new Socket(AddressFamily.InterNetwork, socketType, protocolType);
                socket.Bind(new IPEndPoint(IPAddress.Any, port));
                return true;
            }
            catch (Exception)
            {
                // A reserved range fails with WSAEACCES and an occupied port with WSAEADDRINUSE;
                // neither is worth distinguishing here, and neither should escape.
                return false;
            }
            finally
            {
                if (socket != null)
                {
                    socket.Close();
                }
            }
        }

        private static bool TryGetEphemeralUdpPort(out ushort port)
        {
            port = 0;
            Socket socket = null;
            try
            {
                socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                socket.Bind(new IPEndPoint(IPAddress.Any, 0));
                IPEndPoint boundEndPoint = socket.LocalEndPoint as IPEndPoint;
                if (boundEndPoint == null || boundEndPoint.Port <= 0 || boundEndPoint.Port > ushort.MaxValue)
                {
                    return false;
                }

                port = (ushort)boundEndPoint.Port;
                return true;
            }
            catch (Exception)
            {
                return false;
            }
            finally
            {
                if (socket != null)
                {
                    socket.Close();
                }
            }
        }
    }
}
