# *EmbleMR*: Gaze-Gesture Multimodal Interaction with Real-World Objects in Mixed Reality.

*EmbleMR* uses gaze to ground a physical target object and hand gestures to specify the intended object-centric action. It implements seven referents derived from a gesture elicitation study — *Search, Ask, Compare, Translate, Save, Anchor,* and *Capture* — and additionally provides two baseline input conditions (voice and an object-anchored UI) used in our evaluation.

---

## Repository layout

```
EmbleMR/
├── unity-app/     Unity application for Android XR
│   ├── Assets/Scripts/       gesture recognition, gaze, networking, UI
│   ├── Assets/Resources/     gesture templates, network settings
│   └── Assets/Scenes/        GazeGestureScene (main), CalibrationScene
└── pc-server/     Python companion server
    ├── app.py                main entry point
    ├── calibration.py        gaze calibration routine
    ├── study_control.py      researcher control panel
    ├── object_db/            reference objects for the study environment
    └── vlm_pipeline/         detection, grounding, and action processing
```

The two components communicate over a local network: the headset streams gaze and head orientation over UDP, the egocentric camera view is mirrored to the PC over ADB, and results are returned to the headset for rendering.

---

## System overview

| Stage | Technique |
|---|---|
| Gesture recognition | Finite-state recognizer on-device; trajectory gestures classified with Jackknife |
| Gaze → screen mapping | Ridge regression, calibrated per user |
| Object detection | YOLOE open-vocabulary instance segmentation |
| Object identification | CLIP EVA-02-L/14, cosine similarity against a reference database |
| Depth estimation | Depth Anything V2 |
| Open-ended answering | GPT-4o with web search |
| Speech recognition | Android on-device speech recognizer (voice baseline) |

Trajectory gestures are classified with the **Jackknife** recognizer (Taranta et al., 2017), which is **not redistributed here** because it carries a separate license. See [Setup step 1](#1-obtain-the-jackknife-recognizer) for how to add it.

---

## Setup

### Requirements

- Unity **6000.4.0f1** (Unity 6.4) with Android build support
- An Android XR-based headset with eye tracking and hand tracking
- Python **3.10+** on the companion PC
- `adb` (Android Platform Tools) on the companion PC
- An OpenAI API key (for the *Ask* referent and the voice baseline)

### 1. Obtain the Jackknife recognizer

The Jackknife gesture recognizer is distributed by its authors under a non-commercial academic research license and is therefore not redistributed in this repository. Obtain the C# implementation from [ISUE/Jackknife](https://github.com/ISUE/Jackknife) and place the source files in:

```
unity-app/Assets/Scripts/Gestures/Jackknife/
```

The following files are expected (from the upstream `csharp` directory):

```
Distributions.cs   JackknifeBlades.cs    JackknifeTemplate.cs   Sample.cs
ExponentialMovingAverage.cs   JackknifeFeatures.cs   Mathematics.cs   Vector.cs
JackknifeRecognizer.cs
```

Our recognizer wrapper (`JackknifeUnifiedRecognizer.cs`) and the gesture templates in `unity-app/Assets/Resources/GestureTemplates/` are included and will compile once these files are in place. The Unity project will not compile until this step is completed.

### 2. PC server

```bash
cd pc-server
python -m venv .venv && source .venv/bin/activate
pip install -r requirements.txt
export OPENAI_API_KEY="your-key-here"
```

**Model weights are not included in this repository** and are downloaded on first run:

- YOLOE / YOLOv8 segmentation weights are fetched automatically by `ultralytics` into the working directory.
- CLIP (EVA-02-L/14) and Depth Anything V2 are fetched automatically from the Hugging Face Hub on first use.

Reference-object CLIP embeddings are built on first launch from `object_db/images/` and cached to `object_db/embeddings.npz`.

### 3. Object database

Once the gaze target has been segmented, the cropped region is embedded with CLIP and matched against a small reference database in `pc-server/object_db/`. This lets the system identify *which* instance was grounded when several objects share a category, and it lets *Search*, *Translate*, and *Compare* return identical content across the three input conditions compared in our evaluation.

We include three canned-goods entries (`can_a`, `can_b`, `can_c`) as a working example. To use your own objects, add one folder of reference photographs per object under `object_db/images/<id>/` and a matching entry in `object_db/objects.json`:

```json
{
  "objects": [
    {
      "id": "can_a",
      "name": "display name",
      "result_search": "text shown by the Search referent",
      "text_original": "source text, for Translate",
      "result_translate": "translated text, for Translate"
    }
  ],
  "comparisons": [
    { "pair": ["can_a", "can_b"], "result": "text shown by the Compare referent" }
  ]
}
```

Delete `object_db/embeddings.npz` after changing the images so the cache is rebuilt. The matching threshold is `CLIP_MATCH_MIN_SCORE` in `vlm_pipeline/config.py`.

**Running without a database.** The voice condition does not require the database: when the CLIP lookup finds no match, the vision-language model is told so explicitly and identifies the referent from the camera frame alone, so the voice condition works in any environment without setup.

The gesture and object-UI conditions are database-backed in this implementation. Every gesture handler in `vlm_pipeline/handlers/` reports a recognition failure when the gazed object has no database entry, because the referent results shown to participants were served from the database so that content was identical across the three input conditions being compared. To use these conditions in an arbitrary environment, add your objects to the database as described above, or extend the handlers to fall back to the vision-language model in the same way `vlm_pipeline/voice/voice_pipeline.py` does.

### 4. Network configuration

All network endpoints default to the placeholder address `192.168.0.100`. Replace it with the LAN address of your PC in:

- `unity-app/Assets/Resources/NetworkSettings.asset` (`serverIP`)
- the corresponding fields on the networking components in `Assets/Scenes/GazeGestureScene.unity`, if overridden per-scene

Default ports: `5005` (command, UDP), `5006` (results, UDP), `5007` (voice/object-UI, HTTP).

### 5. Unity application

Open `unity-app/` in Unity 6000.4.0f1, switch the build target to Android, and build `Assets/Scenes/GazeGestureScene.unity` to the headset.

### 6. Running

```bash
adb devices                 # confirm the headset is connected
cd pc-server
python app.py               # starts detection, grounding, and action handlers
python study_control.py     # optional: researcher control panel
```

Before first use, run the gaze calibration to fit the ridge-regression mapping between device-space gaze and the mirrored screen:

```bash
python calibration.py
```

The calibration writes `calibration_ridge_model.json`, which is user-specific and therefore not tracked in this repository.


## License

## Citation
