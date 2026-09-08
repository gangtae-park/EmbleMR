using System.Collections.Generic;
using System.Text;
using UnityEngine;

/*
Single dispatcher for every referent's result card, keyed on payload.gesture.
The class name is legacy (it once handled Search only) and is kept so existing
scene references do not break.

Cards spawn at the gaze position snapshotted at gesture END, offset up and to
the right, and never move afterwards. replacePreviousCard keeps at most one
card alive at a time.
*/

public class ResultCardSpawner : MonoBehaviour
{
    [Header("Refs")]
    public VlmResultReceiver receiver;
    public GestureRouter gestureRouter;
    public EyeGazeReader eyeGazeReader;
    public MsgSender msgSender;
    public Camera referenceCamera;

    [Header("Card Prefabs")]
    public GameObject searchResultCardPrefab;
    public GameObject askQuestionCardPrefab;
    public GameObject askResultCardPrefab;
    public GameObject translateResultCardPrefab;
    public GameObject compareResultCardPrefab;
    public GameObject anchorPinPrefab;

    [Header("Note flow (Save)")]
    [Tooltip("Owns the SaveNoteCard / StickyNote / ViewNoteCard lifecycle. Required to handle Save VLM_RESULT.")]
    public NoteManager noteManager;

    [Header("Capture flow")]
    [Tooltip("Owns the CaptureControlCard lifecycle. Required to handle Capture VLM_RESULT.")]
    public CaptureManager captureManager;

    [Header("Anchor management")]
    [Tooltip("Maximum simultaneous anchor pins. 0 = unlimited. When exceeded the oldest is destroyed (FIFO).")]
    public int maxAnchors = 0;

    [Header("Spawn position (legacy fallback)")]
    [Tooltip("Fallback object distance (metres) when Python doesn't provide depth_meters. Used to compute the object world position from the gaze ray.")]
    public float gazeProjectionDistance = 1.2f;
    [Tooltip("Multiplied with Depth Anything's metric depth_meters before card placement. <1.0 brings cards closer to the user.")]
    [Range(0.1f, 2f)] public float objectDepthScale = 1.0f;

    [Header("Group A placement (Search / Ask / AskResult / VoiceResult / Note)")]
    [Tooltip("Horizontal offset (m) along capture-time camera-right. Positive = right of the object.")]
    public float groupAHorizontalOffset = 0.12f;
    [Tooltip("Vertical offset (m) along capture-time camera-up. Positive = above the object.")]
    public float groupAVerticalOffset = 0.08f;
    [Tooltip("Distance (m) the card is pulled back along the gaze direction toward the user, so it doesn't sit ON the object.")]
    public float groupAPullTowardUser = 0.15f;

    [Header("Group B placement (Translate / Capture)")]
    [Tooltip("Tiny pull toward the user so the card never z-fights with the actual surface. Usually 0.")]
    public float groupBPullTowardUser = 0.0f;

    [Header("Anchor placement (above-object variant of group B)")]
    [Tooltip("Vertical lift (m) applied to the Anchor pin so it floats just above the object. Bigger value -> further above; matches typical bubble radius of ~2.5 cm.")]
    public float anchorAboveOffset = 0.12f;

    [Header("Constant-apparent-size scaling")]
    [Tooltip("When true, every spawned card gets a DistanceConstantSize component so it stays roughly the same screen size at any depth.")]
    public bool enforceConstantApparentSize = true;
    [Tooltip("Distance (m) at which the prefab's authored scale is considered correct. Cards at exactly this depth keep their authored size.")]
    public float constantSizeReferenceDistance = 1.2f;
    [Tooltip("If true, cards closer to the user than the reference distance keep their authored size rather than shrinking.")]
    public bool constantSizeFloorAtAuthored = true;
    [Range(1f, 10f)]
    public float constantSizeMaxMultiplier = 4.0f;

    [Header("Behavior")]
    public bool replacePreviousCard = true;
    public bool verboseLogging = true;

    // Used by ComputeCardSpawnPosition to know which offset profile to apply.
    enum CardPlacementPolicy
    {
        OffsetUpperRightCloser,   // Group A: cards live up/right of the object, slightly closer to user
        AtObject,                 // Group B: cards sit on the object (Translate / Capture)
        AtObjectAbove,            // Anchor: same as AtObject but lifted upward a bit
    }

    struct GazeSnapshot
    {
        public Vector3 cameraPos;
        public Quaternion cameraRot;
        public Vector3 gazeDirWorld;   // unit, world space, at capture time
        public bool isValid;
    }

    private GameObject _currentCard;
    private AskQuestionCard _pendingAskQuestion;
    private Vector3? _overrideNextSpawnPosition;
    private GazeSnapshot _lastGazeSnapshot;
    private readonly Queue<GameObject> _spawnedAnchors = new Queue<GameObject>();

    /// <summary>The AskQuestionCard currently waiting for the user's voice question,
    /// or null if no Ask flow is in progress. Voice recognition components can read
    /// this and call .Submit(text) when they have the transcript.</summary>
    public AskQuestionCard PendingAskQuestion => _pendingAskQuestion;
    public bool HasPendingVoiceListeningCard => _pendingAskQuestion != null && IsVoiceListeningCard(_pendingAskQuestion);

    void OnEnable()
    {
        if (receiver != null)
        {
            receiver.OnResult += HandleResult;
            receiver.OnStreamDelta += HandleStreamDelta;
            receiver.OnStreamEnd += HandleStreamEnd;
        }
        if (gestureRouter != null) gestureRouter.OnCaptureStarted += HandleGestureStarted;
    }

    void OnDisable()
    {
        if (receiver != null)
        {
            receiver.OnResult -= HandleResult;
            receiver.OnStreamDelta -= HandleStreamDelta;
            receiver.OnStreamEnd -= HandleStreamEnd;
        }
        if (gestureRouter != null) gestureRouter.OnCaptureStarted -= HandleGestureStarted;
    }

    // Python anchors in the frame frozen at gesture START, so world-space
    // reconstruction must use the START-time camera pose.

    void HandleGestureStarted()
    {
        CaptureCurrentGazeSnapshot("gesture START");
    }

    public void CaptureCurrentGazeSnapshot(string reason)
    {
        Camera cam = referenceCamera != null ? referenceCamera : Camera.main;
        if (cam == null)
        {
            _lastGazeSnapshot = new GazeSnapshot { isValid = false };
            return;
        }

        Vector3 gazeDir = cam.transform.forward;
        if (eyeGazeReader != null && eyeGazeReader.LatestIsTracked
            && eyeGazeReader.LatestGazeDirection.sqrMagnitude > 0.0001f)
        {
            gazeDir = eyeGazeReader.LatestGazeDirection.normalized;
        }

        _lastGazeSnapshot = new GazeSnapshot
        {
            cameraPos = cam.transform.position,
            cameraRot = cam.transform.rotation,
            gazeDirWorld = gazeDir,
            isValid = true,
        };

        if (verboseLogging)
            Debug.Log($"[ResultCardSpawner] {reason} -> gaze snapshot cam={_lastGazeSnapshot.cameraPos} dir={_lastGazeSnapshot.gazeDirWorld}");
    }

    /// <summary>Pins the next card to a given world position, used by the bubble
    /// menu so cards land on the clicked bubble. Also synthesises a GazeSnapshot so
    /// the per-policy offset still has defined directions; without it the spawn
    /// collapses onto the bubble itself.</summary>
    public void OverrideNextSpawnPosition(Vector3 worldPos)
    {
        _overrideNextSpawnPosition = worldPos;

        Camera cam = referenceCamera != null ? referenceCamera : Camera.main;
        if (cam != null)
        {
            Vector3 toObject = worldPos - cam.transform.position;
            Vector3 gazeDir = toObject.sqrMagnitude > 0.0001f ? toObject.normalized : cam.transform.forward;
            _lastGazeSnapshot = new GazeSnapshot
            {
                cameraPos = cam.transform.position,
                cameraRot = cam.transform.rotation,
                gazeDirWorld = gazeDir,
                isValid = true,
            };
        }

        if (verboseLogging)
            Debug.Log($"[ResultCardSpawner] next spawn override = ({worldPos.x:F3},{worldPos.y:F3},{worldPos.z:F3}) (synthetic snapshot from current camera)");
    }

    /// <summary>Compute the object's world position from the gesture-time snapshot and (if available)
    /// the Python-supplied head-space gaze direction + metric depth. Falls back to the legacy
    /// fixed-distance gaze ray when those payload fields are zero.</summary>
    Vector3 ComputeObjectWorldPosition(VlmResultReceiver.VlmResultPayload payload)
    {
        if (_overrideNextSpawnPosition.HasValue)
        {
            Vector3 pos = _overrideNextSpawnPosition.Value;
            _overrideNextSpawnPosition = null;
            if (verboseLogging)
                Debug.Log($"[ResultCardSpawner] using one-shot override position {pos}");
            return pos;
        }

        Camera cam = referenceCamera != null ? referenceCamera : Camera.main;
        if (!_lastGazeSnapshot.isValid)
        {
            if (cam != null)
                return cam.transform.position + cam.transform.forward * gazeProjectionDistance;
            return transform.position;
        }

        bool hasPayloadAnchor =
            payload != null
            && payload.response != null
            && payload.response.depth_meters > 0.01f;

        if (hasPayloadAnchor)
        {
            Vector3 headDir = new Vector3(
                payload.response.gaze_dir_x,
                payload.response.gaze_dir_y,
                payload.response.gaze_dir_z);
            // Python supplies a unit-length vector when calibration is loaded; if it's
            // zero (no calibration), fall back to the snapshot's world gaze.
            if (headDir.sqrMagnitude < 0.0001f)
            {
                Vector3 worldDir = _lastGazeSnapshot.gazeDirWorld.normalized;
                return _lastGazeSnapshot.cameraPos + worldDir * Mathf.Max(0.05f, payload.response.depth_meters * objectDepthScale);
            }
            Vector3 dirWorld = _lastGazeSnapshot.cameraRot * headDir.normalized;
            return _lastGazeSnapshot.cameraPos + dirWorld * Mathf.Max(0.05f, payload.response.depth_meters * objectDepthScale);
        }

        // No depth from Python -> legacy fixed-distance fallback.
        return _lastGazeSnapshot.cameraPos + _lastGazeSnapshot.gazeDirWorld.normalized * gazeProjectionDistance;
    }

    /// <summary>Apply a prefab-specific placement policy on top of the raw object world position.</summary>
    Vector3 ComputeCardSpawnPosition(VlmResultReceiver.VlmResultPayload payload, CardPlacementPolicy policy)
    {
        Vector3 objectPos = ComputeObjectWorldPosition(payload);
        if (!_lastGazeSnapshot.isValid)
            return objectPos;

        // Capture-time right/up so the offset is "frozen" at the user's head pose
        // at gesture START, rather than tracking the user as they move.
        Vector3 rightDir = _lastGazeSnapshot.cameraRot * Vector3.right;
        Vector3 upDir = _lastGazeSnapshot.cameraRot * Vector3.up;
        Vector3 towardUser = -_lastGazeSnapshot.gazeDirWorld.normalized;

        switch (policy)
        {
            case CardPlacementPolicy.OffsetUpperRightCloser:
                return objectPos
                    + rightDir * groupAHorizontalOffset
                    + upDir * groupAVerticalOffset
                    + towardUser * groupAPullTowardUser;
            case CardPlacementPolicy.AtObjectAbove:
                return objectPos + Vector3.up * anchorAboveOffset + towardUser * groupBPullTowardUser;
            case CardPlacementPolicy.AtObject:
            default:
                return objectPos + towardUser * groupBPullTowardUser;
        }
    }


    void HandleResult(VlmResultReceiver.VlmResultPayload payload)
    {
        if (payload == null) return;
        string gesture = payload.gesture;
        if (string.IsNullOrEmpty(gesture)) return;
        if (gesture == "ObjectUI") return;
        if (gesture == "StudyCountdown") return;  // handled by StudySessionController

        // Study milestone: a result reached the card layer. Ask and Save log
        // from their own hooks instead, since their first payload only opens an
        // input card.
        bool saveHandledByNoteManager = gesture == "Save" && payload.status == "ok";
        if (payload.stage != "object_recognized" && !saveHandledByNoteManager)
            MsgSender.Instance?.SendStudyEvent("result_card_spawn", $"{gesture}/{payload.status}");

        if (gesture == "VoiceAsk")
        {
            SpawnVoiceResultCard(payload);
            return;
        }

        // Anchor handles fail at the spawner level (status=="fail" -> skip).
        // The other cards typically still want to render something on fail
        // (e.g. an error message) so we only fail-gate Anchor here.
        if (gesture == "Anchor")
        {
            SpawnAnchor(payload);
            return;
        }

        // Save is fail-gated just like Anchor: a fail status means Python
        // couldn't identify the object, so we don't open the note UI at all.
        if (gesture == "Save")
        {
            DispatchSave(payload);
            return;
        }

        // Capture is also fail-gated. Successful response opens a sizing card
        // anchored on the object; both-hand pinch (or 10 s timeout) closes it.
        if (gesture == "Capture")
        {
            DispatchCapture(payload);
            return;
        }

        if (payload.response == null) return;

        switch (gesture)
        {
            case "Search":
            case "Search/Find Info": // legacy referent name, kept for old payloads
                SpawnSearchResult(payload);
                break;

            case "Ask":
                DispatchAsk(payload);
                break;

            case "Translate":
                SpawnTranslateResult(payload);
                break;

            case "Compare":
                SpawnCompareResult(payload);
                break;

            case "Capture":
                SpawnGenericResult(payload, ARPanelLayoutKind.StatusCard);
                break;

            case "Save":
            case "Store":
                SpawnGenericResult(payload, ARPanelLayoutKind.NoteCard);
                break;

            case "Mark":
            case "Anchor":
                SpawnGenericResult(payload, ARPanelLayoutKind.AnchorCard);
                break;

            case "Activate":
            case "Deactivate":
                SpawnGenericResult(payload, ARPanelLayoutKind.StatusCard);
                break;

            case "Set":
            case "Change":
                SpawnGenericResult(payload, ARPanelLayoutKind.ControlCard);
                break;

            case "Read":
            case "Sense":
                SpawnGenericResult(payload, ARPanelLayoutKind.SensorCard);
                break;

            default:
                if (verboseLogging)
                    Debug.Log($"[ResultCardSpawner] gesture '{gesture}' has no card handler yet.");
                break;
        }
    }


    void DispatchSave(VlmResultReceiver.VlmResultPayload payload)
    {
        bool failed =
            (payload.status != null && payload.status.Equals("fail", System.StringComparison.OrdinalIgnoreCase))
            || (payload.response != null && !string.IsNullOrEmpty(payload.response.error));
        if (failed)
        {
            if (verboseLogging)
                Debug.Log($"[ResultCardSpawner] Save REJECTED: status={payload.status} reason='{payload.reason}'.");
            return;
        }
        if (payload.response == null) return;
        if (noteManager == null)
        {
            Debug.LogWarning("[ResultCardSpawner] noteManager not assigned; cannot open SaveNoteCard.");
            return;
        }

        Vector3 pos = ComputeCardSpawnPosition(payload, CardPlacementPolicy.OffsetUpperRightCloser);
        Camera cam = referenceCamera != null ? referenceCamera : Camera.main;
        Quaternion rot = (cam != null)
            ? Quaternion.LookRotation(cam.transform.forward, Vector3.up)
            : Quaternion.identity;

        // Voice Save: when the classifier already parsed a note body from the
        // transcript, commit the sticky directly instead of asking again.
        string preFilledNote = payload.response.note_text ?? "";
        if (!string.IsNullOrEmpty(preFilledNote))
        {
            noteManager.CommitNoteDirectly(
                payload.response.object_id ?? "",
                payload.response.name ?? "",
                preFilledNote,
                pos,
                rot
            );
            if (verboseLogging)
                Debug.Log($"[ResultCardSpawner] Save (voice) -> NoteManager.CommitNoteDirectly(name='{payload.response.name}', id='{payload.response.object_id}', text_len={preFilledNote.Length}).");
            return;
        }

        noteManager.BeginNote(
            payload.response.object_id ?? "",
            payload.response.name ?? "",
            pos,
            rot
        );
        if (verboseLogging)
            Debug.Log($"[ResultCardSpawner] Save -> NoteManager.BeginNote(name='{payload.response.name}', id='{payload.response.object_id}').");
    }


    void DispatchCapture(VlmResultReceiver.VlmResultPayload payload)
    {
        bool failed =
            (payload.status != null && payload.status.Equals("fail", System.StringComparison.OrdinalIgnoreCase))
            || (payload.response != null && !string.IsNullOrEmpty(payload.response.error));
        if (failed)
        {
            if (verboseLogging)
                Debug.Log($"[ResultCardSpawner] Capture REJECTED: status={payload.status} reason='{payload.reason}'.");
            return;
        }
        if (payload.response == null) return;
        if (captureManager == null)
        {
            Debug.LogWarning("[ResultCardSpawner] captureManager not assigned; cannot open CaptureControlCard.");
            return;
        }

        // Capture centres on the object itself (AtObject policy).
        Vector3 pos = ComputeCardSpawnPosition(payload, CardPlacementPolicy.AtObject);
        int[] bbox = payload.target_meta != null ? payload.target_meta.bbox : null;
        int[] frameSize = payload.target_meta != null ? payload.target_meta.frame_size : null;

        captureManager.BeginCapture(
            payload.response.name ?? "",
            payload.response.object_id ?? "",
            pos,
            bbox,
            frameSize
        );

        if (verboseLogging)
            Debug.Log($"[ResultCardSpawner] Capture -> CaptureManager.BeginCapture(name='{payload.response.name}', bbox={(bbox != null ? string.Join(",", bbox) : "null")}, frame={(frameSize != null ? string.Join("x", frameSize) : "null")}).");
    }


    void SpawnAnchor(VlmResultReceiver.VlmResultPayload payload)
    {
        // Python signals a fail (DB mismatch, etc.) via status="fail" / stage="ack"
        // (network.py:send_gesture_fail_to_unity), or via response.error on legacy
        // paths. Either way -> skip spawn.
        bool failed =
            (payload.status != null && payload.status.Equals("fail", System.StringComparison.OrdinalIgnoreCase))
            || (payload.response != null && !string.IsNullOrEmpty(payload.response.error));
        if (failed)
        {
            if (verboseLogging)
            {
                string why = !string.IsNullOrEmpty(payload.reason)
                    ? payload.reason
                    : (payload.response != null ? payload.response.error : "(no reason)");
                Debug.Log($"[ResultCardSpawner] anchor REJECTED: status={payload.status} stage={payload.stage} reason='{why}' -- no pin spawned.");
            }
            return;
        }

        if (anchorPinPrefab == null)
        {
            Debug.LogWarning("[ResultCardSpawner] anchorPinPrefab not assigned.");
            return;
        }

        Vector3 pos = ComputeCardSpawnPosition(payload, CardPlacementPolicy.AtObjectAbove);
        Camera cam = referenceCamera != null ? referenceCamera : Camera.main;
        Quaternion rot = (cam != null)
            ? Quaternion.LookRotation(cam.transform.forward, Vector3.up)
            : Quaternion.identity;

        GameObject go = Instantiate(anchorPinPrefab, pos, rot);
        ApplyConstantSize(go);
        var pin = go.GetComponent<AnchorPin>();
        if (pin != null && payload.response != null)
            pin.SetContent(payload.response.name);

        _spawnedAnchors.Enqueue(go);
        EnforceMaxAnchors();

        if (verboseLogging)
            Debug.Log($"[ResultCardSpawner] spawned AnchorPin name='{payload.response?.name}' (total {_spawnedAnchors.Count})");
    }

    void EnforceMaxAnchors()
    {
        if (maxAnchors <= 0) return;
        while (_spawnedAnchors.Count > maxAnchors)
        {
            GameObject oldest = _spawnedAnchors.Dequeue();
            if (oldest != null) Destroy(oldest);
        }
    }

    [ContextMenu("Clear All Anchors")]
    public void ClearAllAnchors()
    {
        while (_spawnedAnchors.Count > 0)
        {
            GameObject go = _spawnedAnchors.Dequeue();
            if (go != null) Destroy(go);
        }
    }


    void SpawnTranslateResult(VlmResultReceiver.VlmResultPayload payload)
    {
        if (translateResultCardPrefab == null)
        {
            Debug.LogWarning("[ResultCardSpawner] translateResultCardPrefab not assigned.");
            return;
        }

        string stage = payload.stage ?? "";
        string srcText = payload.response.name ?? "";
        string translation = payload.response.translation ?? "";

        // Reuse the existing card across stages so the OCR text doesn't flash and the
        // translation visibly fills in. New card only if there's no current Translate
        // card (or the user replaced it via another gesture).
        TranslateResultCard card = _currentCard != null ? _currentCard.GetComponent<TranslateResultCard>() : null;
        if (card == null)
        {
            ReplaceCurrentCard();
            GameObject go = Instantiate(translateResultCardPrefab, ComputeCardSpawnPosition(payload, CardPlacementPolicy.AtObject), Quaternion.identity);
            ApplyConstantSize(go);
            _currentCard = go;
            card = go.GetComponent<TranslateResultCard>();
        }
        if (card == null) return;

        if (stage == "ocr")
        {
            card.SetOcrOnly(srcText);
            if (verboseLogging) Debug.Log($"[ResultCardSpawner] Translate OCR -> '{srcText}'");
        }
        else if (stage == "translation" || !string.IsNullOrEmpty(translation))
        {
            card.SetTranslation(srcText, translation);
            if (verboseLogging) Debug.Log($"[ResultCardSpawner] Translate KO -> '{translation}' (src='{srcText}')");
        }
        else
        {
            // Stage missing or unknown -- fall back to translation-only legacy path.
            card.SetContent(translation);
        }
    }


    void SpawnCompareResult(VlmResultReceiver.VlmResultPayload payload)
    {
        if (compareResultCardPrefab == null)
        {
            // Graceful degrade: when the new prefab isn't wired yet, render as
            // a generic Search-style card using the legacy result_search text.
            Debug.LogWarning("[ResultCardSpawner] compareResultCardPrefab not assigned; falling back to SearchResultCard.");
            SpawnGenericResult(payload, ARPanelLayoutKind.CompareCard);
            return;
        }
        if (payload == null || payload.response == null) return;

        ReplaceCurrentCard();

        GameObject go = Instantiate(compareResultCardPrefab, ComputeCardSpawnPosition(payload, CardPlacementPolicy.OffsetUpperRightCloser), Quaternion.identity);
        ApplyConstantSize(go);

        CompareResultCard card = go.GetComponent<CompareResultCard>();
        if (card != null)
        {
            string nameA = !string.IsNullOrEmpty(payload.response.name_a)
                ? payload.response.name_a
                : SplitNameAOrFallback(payload.response.name);
            string nameB = !string.IsNullOrEmpty(payload.response.name_b)
                ? payload.response.name_b
                : SplitNameBOrFallback(payload.response.name);
            card.SetContent(nameA, nameB, payload.response.compare_rows);
        }

        _currentCard = go;
        if (verboseLogging)
        {
            int rowCount = payload.response.compare_rows != null ? payload.response.compare_rows.Length : 0;
            Debug.Log($"[ResultCardSpawner] spawned CompareResultCard name='{payload.response.name}' rows={rowCount}");
        }
    }

    // "A vs B" -> ("A", "B") split fallback when Python didn't populate name_a/name_b.
    static string SplitNameAOrFallback(string pairName)
    {
        if (string.IsNullOrEmpty(pairName)) return "";
        int idx = pairName.IndexOf(" vs ", System.StringComparison.OrdinalIgnoreCase);
        return idx > 0 ? pairName.Substring(0, idx) : pairName;
    }

    static string SplitNameBOrFallback(string pairName)
    {
        if (string.IsNullOrEmpty(pairName)) return "";
        int idx = pairName.IndexOf(" vs ", System.StringComparison.OrdinalIgnoreCase);
        return idx > 0 && idx + 4 < pairName.Length ? pairName.Substring(idx + 4) : "";
    }


    void SpawnSearchResult(VlmResultReceiver.VlmResultPayload payload)
    {
        if (searchResultCardPrefab == null)
        {
            Debug.LogWarning("[ResultCardSpawner] searchResultCardPrefab not assigned.");
            return;
        }
        ReplaceCurrentCard();

        GameObject go = Instantiate(searchResultCardPrefab, ComputeCardSpawnPosition(payload, CardPlacementPolicy.OffsetUpperRightCloser), Quaternion.identity);
        ApplyConstantSize(go);
        var card = go.GetComponent<SearchResultCard>();
        if (card != null)
            card.SetContent(payload.response.name, payload.response.result_search);
        _currentCard = go;
        if (verboseLogging)
            Debug.Log($"[ResultCardSpawner] spawned SearchResultCard name='{payload.response.name}'");
    }


    void SpawnVoiceResultCard(VlmResultReceiver.VlmResultPayload payload)
    {
        ClearVoiceListeningCards("voice_response");
        ClearAskQuestionCardForVoiceResponse("voice_response");

        string requestId = FirstNonEmpty(
            payload != null ? payload.request_id : "",
            payload != null ? payload.requestId : "");
        string transcript = payload != null && payload.target_meta != null
            ? payload.target_meta.user_question
            : "";
        string answer = VoiceResultBody(payload);
        string title = VoiceResultTitle(payload);

        Debug.Log($"[VOICE_RESULT] server response received request_id={requestId}");
        Debug.Log($"[VOICE_RESULT] transcript='{transcript}'");
        Debug.Log($"[VOICE_RESULT] answer='{answer}'");

        if (string.IsNullOrWhiteSpace(answer))
        {
            string name = payload != null && payload.response != null ? payload.response.name : "";
            if (IsVoiceRequestName(name))
                Debug.LogWarning("[VOICE_RESULT][WARN] ignored placeholder name='Voice request'");
            else
                Debug.LogWarning($"[VOICE_RESULT][WARN] voice response has no displayable result request_id={requestId}");
            return;
        }

        Debug.Log($"[VOICE_RESULT] spawning result card title='{title}'");
        ReplaceCurrentCard();

        if (askResultCardPrefab != null)
        {
            GameObject go = Instantiate(askResultCardPrefab, ComputeCardSpawnPosition(payload, CardPlacementPolicy.OffsetUpperRightCloser), Quaternion.identity);
            ApplyConstantSize(go);
            var card = go.GetComponent<AskResultCard>();
            if (card != null) card.SetContent(title, transcript, answer);
            _currentCard = go;
            Debug.Log($"[RESULT_CARD] spawned VoiceResultCard request_id={requestId}");
            return;
        }

        if (searchResultCardPrefab != null)
        {
            GameObject go = Instantiate(searchResultCardPrefab, ComputeCardSpawnPosition(payload, CardPlacementPolicy.OffsetUpperRightCloser), Quaternion.identity);
            ApplyConstantSize(go);
            var card = go.GetComponent<SearchResultCard>();
            if (card != null) card.SetContent(title, answer);
            _currentCard = go;
            Debug.Log($"[RESULT_CARD] spawned VoiceResultCard request_id={requestId}");
            return;
        }

        Debug.LogWarning("[VOICE_RESULT][WARN] no result card prefab assigned for voice response.");
    }

    void DispatchAsk(VlmResultReceiver.VlmResultPayload payload)
    {
        bool hasAnswer = !string.IsNullOrEmpty(payload.response.answer);
        bool failed = payload.status != null
            && payload.status.Equals("fail", System.StringComparison.OrdinalIgnoreCase);

        if (failed && !hasAnswer)
        {
            payload.response.answer = FirstNonEmpty(
                payload.response != null ? payload.response.error : "",
                payload.reason,
                "No answer was returned.");
            hasAnswer = true;
        }

        if (!hasAnswer) SpawnAskQuestion(payload);
        else            SpawnAskResult(payload);
    }

    void SpawnAskQuestion(VlmResultReceiver.VlmResultPayload payload)
    {
        if (askQuestionCardPrefab == null)
        {
            Debug.LogWarning("[ResultCardSpawner] askQuestionCardPrefab not assigned.");
            return;
        }
        ReplaceCurrentCard();

        GameObject go = Instantiate(askQuestionCardPrefab, ComputeCardSpawnPosition(payload, CardPlacementPolicy.OffsetUpperRightCloser), Quaternion.identity);
        ApplyConstantSize(go);
        var card = go.GetComponent<AskQuestionCard>();
        if (card != null)
        {
            card.SetObjectName(payload.response.name);
            card.OnQuestionSubmitted += HandleQuestionSubmitted;
            _pendingAskQuestion = card;
        }
        _currentCard = go;
        if (verboseLogging)
            Debug.Log($"[ResultCardSpawner] spawned AskQuestionCard name='{payload.response.name}'");
    }

    void HandleQuestionSubmitted(string question)
    {
        if (msgSender == null)
        {
            Debug.LogWarning("[ResultCardSpawner] msgSender not assigned; can't forward question.");
            return;
        }
        msgSender.SendAskQuestion(question);
        if (verboseLogging)
            Debug.Log($"[ResultCardSpawner] forwarded question to Python: '{question}'");
    }

    void SpawnAskResult(VlmResultReceiver.VlmResultPayload payload)
    {
        if (askResultCardPrefab == null)
        {
            Debug.LogWarning("[ResultCardSpawner] askResultCardPrefab not assigned.");
            return;
        }

        // Pull the user's question from the AskQuestionCard if still around,
        // otherwise from target_meta.user_question (Python echoes it back).
        string question = "";
        if (_pendingAskQuestion != null && !string.IsNullOrEmpty(_pendingAskQuestion.SubmittedQuestion))
            question = _pendingAskQuestion.SubmittedQuestion;
        else if (payload.target_meta != null && !string.IsNullOrEmpty(payload.target_meta.user_question))
            question = payload.target_meta.user_question;

        ReplaceCurrentCard();
        _pendingAskQuestion = null;

        GameObject go = Instantiate(askResultCardPrefab, ComputeCardSpawnPosition(payload, CardPlacementPolicy.OffsetUpperRightCloser), Quaternion.identity);
        ApplyConstantSize(go);
        var card = go.GetComponent<AskResultCard>();
        if (card != null)
            card.SetContent(DisplayNameForAskResult(payload), question, payload.response.answer);
        _currentCard = go;
        if (verboseLogging)
            Debug.Log($"[ResultCardSpawner] spawned AskResultCard name='{payload.response.name}'");
    }


    // Tracked separately from _currentCard so deltas keep appending to the right
    // card, and stop cleanly if the user replaces it mid-stream.
    private AskResultCard _streamingAskCard;
    private string _streamingAskStreamId;
    private string _streamingAskQuestion;
    private TranslateResultCard _streamingTranslateCard;
    private string _streamingTranslateStreamId;

    void HandleStreamDelta(VlmResultReceiver.VlmStreamDeltaPayload payload)
    {
        if (payload == null || string.IsNullOrEmpty(payload.gesture)) return;

        switch (payload.gesture)
        {
            case "Ask":
                HandleAskStreamDelta(payload);
                break;
            case "Translate":
                HandleTranslateStreamDelta(payload);
                break;
        }
    }

    void HandleStreamEnd(VlmResultReceiver.VlmStreamEndPayload payload)
    {
        if (payload == null || string.IsNullOrEmpty(payload.gesture)) return;

        switch (payload.gesture)
        {
            case "Ask":
                HandleAskStreamEnd(payload);
                break;
            case "Translate":
                HandleTranslateStreamEnd(payload);
                break;
        }
    }

    void HandleAskStreamDelta(VlmResultReceiver.VlmStreamDeltaPayload payload)
    {
        // First delta: swap the showing card for a fresh AskResultCard at the same
        // world position, so streaming starts where the user was looking.
        if (_streamingAskCard == null || _streamingAskStreamId != payload.stream_id)
        {
            SpawnStreamingAskCard(payload);
        }
        if (_streamingAskCard != null)
            _streamingAskCard.AppendAnswerDelta(payload.delta);
    }

    void SpawnStreamingAskCard(VlmResultReceiver.VlmStreamDeltaPayload payload)
    {
        if (askResultCardPrefab == null)
        {
            Debug.LogWarning("[ResultCardSpawner] askResultCardPrefab not assigned; can't stream Ask answer.");
            return;
        }

        // Keep the phase-1 card's position when there is one; otherwise derive it
        // from the seq=0 delta's target_meta.
        Vector3 spawnPos;
        if (_currentCard != null)
        {
            spawnPos = _currentCard.transform.position;
        }
        else
        {
            var synth = new VlmResultReceiver.VlmResultPayload
            {
                gesture = payload.gesture,
                target_meta = payload.target_meta,
            };
            spawnPos = ComputeCardSpawnPosition(synth, CardPlacementPolicy.OffsetUpperRightCloser);
        }

        // Pull the user's question from the AskQuestionCard if still around.
        string question =
            (_pendingAskQuestion != null && !string.IsNullOrEmpty(_pendingAskQuestion.SubmittedQuestion))
                ? _pendingAskQuestion.SubmittedQuestion
                : (payload.target_meta != null ? payload.target_meta.user_question : "");

        ReplaceCurrentCard();
        _pendingAskQuestion = null;

        GameObject go = Instantiate(askResultCardPrefab, spawnPos, Quaternion.identity);
        ApplyConstantSize(go);
        _currentCard = go;
        _streamingAskCard = go.GetComponent<AskResultCard>();
        _streamingAskStreamId = payload.stream_id;
        _streamingAskQuestion = question;
        if (_streamingAskCard != null)
        {
            // Object name is filled by the END packet's response; use a
            // placeholder title until then so the card isn't blank.
            _streamingAskCard.BeginStreaming("...", question);
        }
        // User-study milestone: the AskResultCard replacing the question
        // card IS Ask's result card.
        MsgSender.Instance?.SendStudyEvent("result_card_spawn", "Ask/ok");
        if (verboseLogging)
            Debug.Log($"[ResultCardSpawner] Ask streaming card spawned stream_id={payload.stream_id}");
    }

    void HandleAskStreamEnd(VlmResultReceiver.VlmStreamEndPayload payload)
    {
        if (_streamingAskCard == null || _streamingAskStreamId != payload.stream_id) return;

        string finalAnswer = payload.response != null ? payload.response.answer : "";
        string title = (payload.response != null && !string.IsNullOrEmpty(payload.response.name))
            ? payload.response.name
            : "Unknown";
        // Reset the title now that we know the real object name.
        _streamingAskCard.SetContent(title, _streamingAskQuestion, finalAnswer);
        _streamingAskCard.EndStreaming(finalAnswer);
        _streamingAskCard = null;
        _streamingAskStreamId = null;
        _streamingAskQuestion = null;
        if (verboseLogging)
            Debug.Log($"[ResultCardSpawner] Ask stream ended status={payload.status} len={(finalAnswer != null ? finalAnswer.Length : 0)}");
    }

    void HandleTranslateStreamDelta(VlmResultReceiver.VlmStreamDeltaPayload payload)
    {
        // TranslateResultCard is already spawned by the earlier OCR-stage
        // VLM_RESULT packet, so we mostly just append. The first delta clears
        // the "번역 중..." placeholder via BeginStreamingTranslation.
        if (_streamingTranslateCard == null || _streamingTranslateStreamId != payload.stream_id)
        {
            var card = _currentCard != null ? _currentCard.GetComponent<TranslateResultCard>() : null;
            if (card == null)
            {
                if (verboseLogging)
                    Debug.LogWarning("[ResultCardSpawner] Translate stream delta arrived but no TranslateResultCard is showing; the OCR-stage packet may have been dropped.");
                return;
            }
            _streamingTranslateCard = card;
            _streamingTranslateStreamId = payload.stream_id;
            _streamingTranslateCard.BeginStreamingTranslation();
        }
        _streamingTranslateCard.AppendTranslationDelta(payload.delta);
    }

    void HandleTranslateStreamEnd(VlmResultReceiver.VlmStreamEndPayload payload)
    {
        if (_streamingTranslateCard == null || _streamingTranslateStreamId != payload.stream_id) return;

        string finalTranslation = payload.response != null ? payload.response.translation : "";
        _streamingTranslateCard.EndStreamingTranslation(finalTranslation);
        _streamingTranslateCard = null;
        _streamingTranslateStreamId = null;
        if (verboseLogging)
            Debug.Log($"[ResultCardSpawner] Translate stream ended status={payload.status} len={(finalTranslation != null ? finalTranslation.Length : 0)}");
    }


    void SpawnGenericResult(VlmResultReceiver.VlmResultPayload payload, ARPanelLayoutKind layoutKind)
    {
        if (searchResultCardPrefab == null)
        {
            Debug.LogWarning("[ResultCardSpawner] generic panel fallback requires searchResultCardPrefab.");
            return;
        }
        ReplaceCurrentCard();

        GameObject go = Instantiate(searchResultCardPrefab, ComputeCardSpawnPosition(payload, CardPlacementPolicy.OffsetUpperRightCloser), Quaternion.identity);
        ApplyConstantSize(go);
        var card = go.GetComponent<SearchResultCard>();
        if (card != null)
            card.SetContent(BuildGenericTitle(payload, layoutKind), BuildGenericBody(payload, layoutKind));
        _currentCard = go;

        if (verboseLogging)
            Debug.Log($"[ResultCardSpawner] spawned generic {layoutKind} for gesture='{payload.gesture}'");
    }

    static string BuildGenericTitle(VlmResultReceiver.VlmResultPayload payload, ARPanelLayoutKind layoutKind)
    {
        string name = payload != null && payload.response != null ? payload.response.name : "";
        if (!string.IsNullOrEmpty(name)) return name;

        string gesture = payload != null ? payload.gesture : "";
        switch (layoutKind)
        {
            case ARPanelLayoutKind.CompareCard: return "Compare";
            case ARPanelLayoutKind.NoteCard: return "Note";
            case ARPanelLayoutKind.AnchorCard: return "Marker anchored";
            case ARPanelLayoutKind.SensorCard: return "Read / Sense";
            case ARPanelLayoutKind.ControlCard: return "Set / Change";
            case ARPanelLayoutKind.StatusCard:
                return string.IsNullOrEmpty(gesture) ? "Status" : gesture;
            default:
                return string.IsNullOrEmpty(gesture) ? "Status" : gesture;
        }
    }

    static string BuildGenericBody(VlmResultReceiver.VlmResultPayload payload, ARPanelLayoutKind layoutKind)
    {
        VlmResultReceiver.VlmResponse response = payload != null ? payload.response : null;
        string best = FirstNonEmpty(
            response != null ? response.answer : "",
            response != null ? response.info : "",
            response != null ? response.description : "",
            response != null ? response.result_search : "",
            response != null ? response.translation : "",
            response != null ? response.raw : ""
        );

        if (!string.IsNullOrEmpty(best))
            return layoutKind == ARPanelLayoutKind.CompareCard ? CompactPlainText(best) : best;

        string gesture = payload != null ? payload.gesture : "";
        switch (layoutKind)
        {
            case ARPanelLayoutKind.StatusCard:
                if (gesture == "Activate") return "Activated";
                if (gesture == "Deactivate") return "Deactivated";
                return "Image captured and saved";
            case ARPanelLayoutKind.NoteCard:
                return "Saved memo or extracted information will appear here.";
            case ARPanelLayoutKind.AnchorCard:
                return "Marker anchored";
            case ARPanelLayoutKind.SensorCard:
                return "CO2      --\nHCHO     --\nTVOC     --\nTEMP     --\nHUMI     --";
            case ARPanelLayoutKind.ControlCard:
                return "Control panel placeholder";
            case ARPanelLayoutKind.CompareCard:
                return "Comparison result unavailable.";
            default:
                return "";
        }
    }

    static string CompactPlainText(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        string[] lines = text.Split('\n');
        StringBuilder builder = new StringBuilder();
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i].Trim();
            if (line.Length == 0) continue;
            if (builder.Length > 0) builder.Append('\n');
            builder.Append(line);
        }
        return builder.ToString();
    }

    static string FirstNonEmpty(params string[] values)
    {
        if (values == null) return "";
        for (int i = 0; i < values.Length; i++)
        {
            if (!string.IsNullOrWhiteSpace(values[i])) return values[i];
        }
        return "";
    }

    static bool IsVoiceListeningCard(AskQuestionCard card)
    {
        return card != null && IsVoiceRequestName(card.ObjectName);
    }

    static bool IsVoiceRequestName(string value)
    {
        return !string.IsNullOrWhiteSpace(value)
            && value.Trim().Equals("Voice request", System.StringComparison.OrdinalIgnoreCase);
    }

    static string DisplayNameForAskResult(VlmResultReceiver.VlmResultPayload payload)
    {
        return payload != null && payload.response != null ? payload.response.name : "";
    }

    static string VoiceResultTitle(VlmResultReceiver.VlmResultPayload payload)
    {
        string name = payload != null && payload.response != null ? payload.response.name : "";
        if (!IsVoiceRequestName(name) && !string.IsNullOrWhiteSpace(name))
            return name;
        return "Voice result";
    }

    static string VoiceResultBody(VlmResultReceiver.VlmResultPayload payload)
    {
        VlmResultReceiver.VlmResponse response = payload != null ? payload.response : null;
        return FirstNonEmpty(
            response != null ? response.answer : "",
            response != null ? response.result : "",
            response != null ? response.text : "",
            response != null ? response.result_search : "",
            response != null ? response.info : "",
            response != null ? response.description : "",
            response != null ? response.raw : "",
            response != null ? response.error : "",
            payload != null ? payload.reason : "");
    }


    public void ClearVoiceListeningCards(string reason = "cleanup")
    {
        bool removed = false;

        if (_pendingAskQuestion != null && IsVoiceListeningCard(_pendingAskQuestion))
        {
            _pendingAskQuestion.OnQuestionSubmitted -= HandleQuestionSubmitted;
            GameObject cardObject = _pendingAskQuestion.gameObject;
            if (cardObject != null) Destroy(cardObject);
            if (_currentCard == cardObject) _currentCard = null;
            _pendingAskQuestion = null;
            removed = true;
        }

        if (_currentCard != null)
        {
            AskQuestionCard card = _currentCard.GetComponent<AskQuestionCard>();
            if (card != null && IsVoiceListeningCard(card))
            {
                if (_pendingAskQuestion == card)
                {
                    card.OnQuestionSubmitted -= HandleQuestionSubmitted;
                    _pendingAskQuestion = null;
                }
                Destroy(_currentCard);
                _currentCard = null;
                removed = true;
            }
        }

        if (removed)
            Debug.Log($"[VOICE_UI] listening panel hidden reason={reason}");
    }

    bool ClearAskQuestionCardForVoiceResponse(string reason)
    {
        bool removed = false;

        if (_pendingAskQuestion != null)
        {
            _pendingAskQuestion.OnQuestionSubmitted -= HandleQuestionSubmitted;
            GameObject cardObject = _pendingAskQuestion.gameObject;
            if (cardObject != null) Destroy(cardObject);
            if (_currentCard == cardObject) _currentCard = null;
            _pendingAskQuestion = null;
            removed = true;
        }

        if (_currentCard != null)
        {
            AskQuestionCard card = _currentCard.GetComponent<AskQuestionCard>();
            if (card != null)
            {
                Destroy(_currentCard);
                _currentCard = null;
                removed = true;
            }
        }

        if (removed)
        {
            Debug.LogWarning("[VOICE_RESULT][WARN] response routed to listening card; forcing result mode");
            Debug.Log($"[VOICE_UI] listening panel hidden reason={reason}");
        }

        return removed;
    }

    public void RemoveCardsBySource(string source)
    {
        if (string.IsNullOrWhiteSpace(source)) return;
        if (source == "voice-listening" || source == "voice")
            ClearVoiceListeningCards(source);
    }

    void ReplaceCurrentCard()
    {
        if (!replacePreviousCard) return;
        if (_pendingAskQuestion != null)
        {
            _pendingAskQuestion.OnQuestionSubmitted -= HandleQuestionSubmitted;
            _pendingAskQuestion = null;
        }
        if (_currentCard != null)
        {
            Destroy(_currentCard);
            _currentCard = null;
        }
    }

    /// <summary>Attach a DistanceConstantSize so the card keeps the same apparent
    /// screen size at any depth. Skipped when the spawner-level toggle is off
    /// or the prefab already includes its own size policy.</summary>
    void ApplyConstantSize(GameObject go)
    {
        if (!enforceConstantApparentSize || go == null) return;
        DistanceConstantSize comp = go.GetComponent<DistanceConstantSize>();
        if (comp == null) comp = go.AddComponent<DistanceConstantSize>();
        comp.referenceCamera = referenceCamera != null ? referenceCamera : Camera.main;
        comp.referenceDistanceMeters = constantSizeReferenceDistance;
        comp.floorAtAuthoredSize = constantSizeFloorAtAuthored;
        comp.maxScaleMultiplier = constantSizeMaxMultiplier;
    }
}
