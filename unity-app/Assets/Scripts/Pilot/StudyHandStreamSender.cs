using System.Collections.Generic;
using System.Globalization;
using System.Net.Sockets;
using System.Text;
using UnityEngine;
using UnityEngine.XR.Hands;

/*
Streams both hands' 25 joint positions to MacProgram for the user-study
motor logs. One UDP datagram per tick:

  HAND,<seq>,<t>,<lTracked>,<rTracked>,<75 left x,y,z>,<75 right x,y,z>

Joint order and coordinate convention match PilotSender exactly (wrist,
thumb x4, then 5 joints per finger; CAMERA-LOCAL positions:
p_local = camRot^-1 * (p_world - camPos)). The study gaze CSV carries the
head quaternion, so world positions can be reconstructed offline.

F3 precision (1 mm) keeps the datagram ~1.1 KB -- under the WiFi MTU and
MacProgram's 2 KB receive buffer. Streams continuously; MacProgram attaches
the freshest sample to each gaze row and records only while a study session
is active, so idle streaming costs nothing on disk.

Drop on any always-active GameObject in the main scene; no wiring needed
beyond the shared NetworkSettings asset.
*/
public class StudyHandStreamSender : MonoBehaviour
{
    [Header("Network")]
    [Tooltip("Optional explicit asset; when null, Resources/NetworkSettings.asset is used.")]
    public NetworkSettings networkSettings;
    private string serverIP = "192.168.0.100";
    private int port = 5005;

    [Header("Send Rate")]
    [Tooltip("Match MsgSender.sendHz so hand rows pair 1:1 with gaze rows.")]
    public float sendHz = 30f;

    // Same 25-joint order as PilotSender (see its header for the rationale).
    static readonly XRHandJointID[] JointsPerHand =
    {
        XRHandJointID.Wrist,
        XRHandJointID.ThumbMetacarpal, XRHandJointID.ThumbProximal, XRHandJointID.ThumbDistal, XRHandJointID.ThumbTip,
        XRHandJointID.IndexMetacarpal, XRHandJointID.IndexProximal, XRHandJointID.IndexIntermediate, XRHandJointID.IndexDistal, XRHandJointID.IndexTip,
        XRHandJointID.MiddleMetacarpal, XRHandJointID.MiddleProximal, XRHandJointID.MiddleIntermediate, XRHandJointID.MiddleDistal, XRHandJointID.MiddleTip,
        XRHandJointID.RingMetacarpal, XRHandJointID.RingProximal, XRHandJointID.RingIntermediate, XRHandJointID.RingDistal, XRHandJointID.RingTip,
        XRHandJointID.LittleMetacarpal, XRHandJointID.LittleProximal, XRHandJointID.LittleIntermediate, XRHandJointID.LittleDistal, XRHandJointID.LittleTip,
    };

    private UdpClient _client;
    private float _nextSendTime;
    private int _seq;
    private XRHandSubsystem _handSubsystem;
    private static List<XRHandSubsystem> s_subs;
    private readonly StringBuilder _sb = new StringBuilder(2048);

    void Start()
    {
        NetworkSettings settings = networkSettings != null ? networkSettings : NetworkSettings.Instance;
        if (settings != null)
        {
            if (!string.IsNullOrEmpty(settings.serverIP)) serverIP = settings.serverIP;
            if (settings.commandUdpPort > 0) port = settings.commandUdpPort;
        }
        _client = new UdpClient();
        TryGetHandSubsystem(out _handSubsystem);
        Debug.Log($"[StudyHandStream] streaming to {serverIP}:{port} at {sendHz} Hz");
    }

    void OnDestroy()
    {
        _client?.Close();
        _client = null;
    }

    void Update()
    {
        if (_client == null || Time.unscaledTime < _nextSendTime) return;
        _nextSendTime = Time.unscaledTime + 1f / Mathf.Max(1f, sendHz);

        if (_handSubsystem == null || !_handSubsystem.running)
            TryGetHandSubsystem(out _handSubsystem);

        Camera cam = Camera.main;
        if (cam == null) return;
        Transform camT = cam.transform;
        Quaternion invCamRot = Quaternion.Inverse(camT.rotation);

        bool leftTracked = _handSubsystem != null && _handSubsystem.leftHand.isTracked;
        bool rightTracked = _handSubsystem != null && _handSubsystem.rightHand.isTracked;

        _sb.Length = 0;
        _sb.Append("HAND,")
           .Append(_seq.ToString(CultureInfo.InvariantCulture)).Append(',')
           .Append(Time.unscaledTime.ToString("F4", CultureInfo.InvariantCulture)).Append(',')
           .Append(leftTracked ? '1' : '0').Append(',')
           .Append(rightTracked ? '1' : '0').Append(',');

        AppendHandJoints(_handSubsystem != null ? _handSubsystem.leftHand : default, leftTracked, camT.position, invCamRot);
        AppendHandJoints(_handSubsystem != null ? _handSubsystem.rightHand : default, rightTracked, camT.position, invCamRot);

        if (_sb[_sb.Length - 1] == ',') _sb.Length -= 1;

        _seq++;
        byte[] data = Encoding.UTF8.GetBytes(_sb.ToString());
        _client.Send(data, data.Length, serverIP, port);
    }

    void AppendHandJoints(XRHand hand, bool tracked, Vector3 camPos, Quaternion invCamRot)
    {
        for (int i = 0; i < JointsPerHand.Length; i++)
        {
            Vector3 local = Vector3.zero;
            if (tracked && hand.GetJoint(JointsPerHand[i]).TryGetPose(out Pose pose))
                local = invCamRot * (pose.position - camPos);
            _sb.Append(local.x.ToString("F3", CultureInfo.InvariantCulture)).Append(',')
               .Append(local.y.ToString("F3", CultureInfo.InvariantCulture)).Append(',')
               .Append(local.z.ToString("F3", CultureInfo.InvariantCulture)).Append(',');
        }
    }

    static void TryGetHandSubsystem(out XRHandSubsystem subsystem)
    {
        subsystem = null;
        if (s_subs == null) s_subs = new List<XRHandSubsystem>();
        SubsystemManager.GetSubsystems(s_subs);
        foreach (var s in s_subs)
        {
            if (s.running) { subsystem = s; return; }
        }
        if (s_subs.Count > 0) subsystem = s_subs[0];
    }
}
