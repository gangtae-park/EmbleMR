# EmbleMR: Gaze-Gesture Multimodal Interaction with Real-World Objects in Mixed Reality

**EmbleMR** is a research system for interacting with physical objects through gaze and hand gestures. Gaze specifies **which object** the user intends to interact with, while a gesture specifies **what action** to perform.

The system implements seven object-centric actions derived from a gesture elicitation study: *Search, Ask, Compare, Translate, Save, Anchor,* and *Capture*. It also implements the object-anchored UI and voice-based interaction conditions used in our comparative user study.

This repository contains both components of the system: a Unity application running on an **Android XR headset** (Samsung Galaxy XR) and a Python companion program running on a **Mac/PC**. Both components are required for the complete interaction pipeline.

## System architecture

EmbleMR separates real-time XR input and rendering from computationally intensive visual perception and interaction processing.

```mermaid
flowchart LR
    subgraph XR["Android XR headset · Unity"]
        G["Eye gaze and head pose"]
        H["Hand gesture recognition"]
        V["Speech recognition / object UI"]
        S["Composited MR view"]
        R["Spatial result cards and feedback"]
    end
    subgraph PC["Mac / PC · Python"]
        F["ADB + FFmpeg video decoding"]
        P["Gaze mapping and target grounding"]
        O["Object segmentation and identification"]
        D["Depth estimation"]
        A["Action processing"]
        B["Local object database"]
    end
    G -->|"UDP 5005"| P
    H -->|"UDP 5005"| P
    V -->|"HTTP 5007 / UDP 5005"| P
    S -->|"ADB H.264 stream"| F
    F --> P
    P --> O
    O --> D
    O --> A
    D --> A
    B --> A
    A -->|"UDP 5006"| R
    A <-->|"API requests, when needed"| L["OpenAI API"]
```

| Component | Platform | Responsibilities |
| --- | --- | --- |
| [Android XR application](unity-app/) | Unity / C# | Acquires eye gaze, head pose and hand tracking; recognizes gestures on the headset; provides speech input and object-anchored UI; sends interaction events to the companion program; renders results and feedback in MR. |
| [Companion server](pc-server/) | Python / macOS | Receives tracking and interaction events; decodes the mirrored headset view; maps gaze onto the image; identifies the target object; estimates its depth; executes the requested action and returns results to the headset. Includes a researcher-facing visualization and study control panel. |

### Interaction pipeline

1. The headset continuously transmits gaze direction, tracking status and head orientation. Gestures and other interaction events specify the intended action.
2. The companion program obtains the headset's composited MR view via Android Debug Bridge (ADB) and decodes the H.264 stream with FFmpeg. This captures the passthrough view used for object grounding, rather than relying on a Unity screenshot.
3. A participant-specific ridge regression model maps the gaze signal to image coordinates. The corresponding image region is segmented and matched against reference objects when required.
4. Depth estimation and the inverse gaze mapping provide spatial information for rendering results near the physical object.
5. The server executes the action using local data or an external vision-language model where appropriate, then returns the result to Unity.

### Supported interaction techniques

| Action | Function |
| --- | --- |
| Search | Retrieve a brief overview of the selected physical object. |
| Ask | Ask open-ended questions about the selected object. |
| Compare | Select two physical objects and compare their attributes. |
| Translate | Display a translation associated with the selected object. |
| Save | Create and attach a note to a physical object. |
| Anchor | Place a spatial marker at the selected object. |
| Capture | Capture an image of the selected object. |

The comparative study also uses **UI**, which presents an object-anchored action menu, and **Voice**, which combines spoken commands with gaze-based target grounding.

## Repository structure

```text
EmbleMR/
├── unity-app/                         # Android XR application
│   ├── Assets/
│   │   ├── Scripts/                   # Gaze, gestures, networking, UI and spatial results
│   │   ├── Resources/                 # Gesture templates and shared network settings
│   │   └── Scenes/
│   │       ├── CalibrationScene.unity # Gaze calibration and optional evaluation
│   │       └── GazeGestureScene.unity # Main interaction application
│   ├── Packages/                      # Unity dependencies
│   └── ProjectSettings/               # XR and build configuration
├── pc-server/                         # Python companion program
│   ├── app.py                         # Main server and live visualization
│   ├── calibration.py                 # Gaze calibration and ridge model fitting
│   ├── study_control.py               # Optional researcher control panel
│   ├── requirements.txt               # Python dependencies
│   ├── object_db/                     # Reference images and curated object information
│   └── vlm_pipeline/                  # Perception, grounding, communication and action handlers
├── LICENSE
└── README.md
```

See the [companion server module overview](pc-server/README.md) for a more detailed breakdown of the Python implementation.

## Requirements

### Android XR application

- Samsung Galaxy XR, or a compatible Android XR headset with eye tracking, hand tracking and access to the required XR APIs. Other headsets have not been validated here.
- Unity **6000.4.0f1** (Unity 6.4), with Android Build Support, SDK, NDK and OpenJDK.
- Android XR OpenXR, XR Hands and XR Interaction Toolkit dependencies, as specified in [Packages/manifest.json](unity-app/Packages/manifest.json).
- ADB debugging enabled on the headset and the required eye-tracking, hand-tracking and microphone permissions granted.

### Mac/PC companion program

- Python **3.10+**; the dependency configuration was tested on macOS (Apple Silicon) with Python 3.10.
- Android SDK Platform-Tools (`adb`) and `ffmpeg`, both available on the command line.
- An OpenAI API key for cloud-backed features, including open-ended Ask and voice-command processing.
- Internet access for downloading model weights and for cloud-backed features. Other desktop platforms may require additional configuration and have not been verified here.
- The headset and companion computer must be reachable on the same local network, with an authorized ADB connection.

## Installation

### 1. Clone the repository

```bash
git clone https://github.com/gangtae-park/EmbleMR.git
cd EmbleMR
```

### 2. Prepare the Android XR project

EmbleMR uses the [Jackknife](https://github.com/ISUE/Jackknife) gesture recognizer (Taranta et al., 2017) for trajectory-based gestures. Its implementation is not redistributed in this repository; obtain the C# source from the upstream project's `csharp` directory under its own license.

Place the following files in `unity-app/Assets/Scripts/Gestures/Jackknife/` (create the directory if necessary):

```text
Distributions.cs
ExponentialMovingAverage.cs
JackknifeBlades.cs
JackknifeFeatures.cs
JackknifeRecognizer.cs
JackknifeTemplate.cs
Mathematics.cs
Sample.cs
Vector.cs
```

The EmbleMR-specific wrapper and gesture templates are already included. The Unity project will not compile until the upstream recognizer is added.

Open `unity-app/` in Unity Hub using Unity 6000.4.0f1. Switch the build target to Android and confirm that the Android XR/OpenXR provider is configured. Include both `CalibrationScene.unity` (first) and `GazeGestureScene.unity` in the build.

### 3. Prepare the companion program

Install ADB and FFmpeg, if they are not already installed. On macOS with Homebrew:

```bash
brew install --cask android-platform-tools
brew install ffmpeg
```

From the repository root:

```bash
cd pc-server
python3 -m venv .venv
source .venv/bin/activate
python -m pip install -r requirements.txt
export OPENAI_API_KEY="your-key-here"
```

The API key is read from the environment; do not place it in source files or commit it to Git. Set it in each terminal that launches a cloud-enabled server process.

Model weights are not distributed with EmbleMR. The perception models are downloaded when first initialized, and reference-object CLIP embeddings are generated from the local example images and cached in `object_db/embeddings.npz`. Initial startup may take longer than subsequent runs.

### 4. Configure the connection

Find the companion computer's local IPv4 address. In Unity, open [Assets/Resources/NetworkSettings.asset](unity-app/Assets/Resources/NetworkSettings.asset) and replace the placeholder `serverIP` value (`192.168.0.100`) with that address, then build/install the application on the headset.

The default communication channels are:

| Channel | Direction | Purpose |
| --- | --- | --- |
| UDP 5005 | Headset → Mac/PC | Gaze, head pose, gesture events, calibration and interaction messages |
| UDP 5006 | Mac/PC → Headset | Action results, streamed responses and interaction feedback |
| HTTP 5007 | Headset → Mac/PC | Speech transcripts, Ask follow-up and object-UI requests |
| ADB | Headset → Mac/PC (video) | Mirrored MR view, decoded by FFmpeg |

If changing ports, update the corresponding Unity and Python settings consistently. Allow the required connections through the local firewall. The Python server normally derives the headset's address from incoming traffic.

Verify the ADB connection:

```bash
adb devices
ffmpeg -version
```

The headset should appear as an authorized device in the ADB device list. Use a trusted local network; the experimental UDP/HTTP services are not designed for public Internet exposure.

## Running EmbleMR

Run the Python scripts from `pc-server/` with the virtual environment activated. Keep the headset connected via ADB throughout calibration and use.

### 1. Calibrate the user's gaze

On the companion computer:

```bash
python calibration.py
```

Launch the Unity application and enter `CalibrationScene`. Look at each of the nine calibration targets and complete the pinch-hold interaction on each target. Complete the subsequent gaze evaluation if enabled (the headset displays a **Test Start** target).

The calibration process produces:

- `calibration_gaze_samples.csv` — per-user calibration samples.
- `calibration_ridge_model.json` — fitted forward and inverse ridge regression mappings.

Before proceeding, verify that the model file was created and stop the calibration program if it is still running. **Do not run `calibration.py` and `app.py` simultaneously:** both listen on UDP port 5005, and both can use the ADB video stream.

### 2. Start the main companion server

```bash
python app.py
```

The program loads the calibration model, perception models and object database, starts the UDP/HTTP services, and opens an OpenCV window showing the live headset view and interaction/target visualization.

Enter `GazeGestureScene` on the headset (the calibration scene normally transitions to it). Once the server is ready and receiving the video and gaze streams, interact with the physical objects using the gesture vocabulary or the comparison conditions.

### 3. Start the researcher control panel (optional)

Open a **separate terminal**, activate the same virtual environment and run:

```bash
cd EmbleMR/pc-server
source .venv/bin/activate
python study_control.py
```

This panel supports researcher-controlled trial/session events and logging for the user study. It is not required for ordinary interaction.

## Implementation details

| Processing stage | Technique | Location |
| --- | --- | --- |
| Gaze and head pose acquisition | Android XR tracking through Unity/OpenXR | Headset |
| Gesture recognition | On-device hand-pose recognition and Jackknife trajectory classification | Headset |
| Speech recognition | Android speech recognition | Headset |
| Gaze-to-image mapping | User-specific ridge regression and head-motion compensation | Mac/PC |
| Object segmentation | YOLOE open-vocabulary instance segmentation | Mac/PC |
| Object identification | OpenCLIP EVA-02-L/14-336, cosine similarity against reference images | Mac/PC |
| Metric depth | Depth Anything V2 Metric Indoor | Mac/PC |
| Text recognition | EasyOCR, where required | Mac/PC |
| Action processing | Curated local database; GPT-4o for open-ended Ask (with web search) and voice-command routing | Mac/PC |
| Spatial results | Unity result cards, markers and interaction feedback | Headset |

### Adapting the object database

This public release includes a small example database of **three canned products**, rather than all nine reference objects from the study.

- Add your objects and curated information to [pc-server/object_db/objects.json](pc-server/object_db/objects.json).
- Add reference images under `pc-server/object_db/images/<object_id>/`; the folder name must match the object's ID.
- Set the relevant YOLOE category prompts in [pc-server/vlm_pipeline/config.py](pc-server/vlm_pipeline/config.py) (`SEG_PROMPT_CLASSES`).
- Restart the companion program to rebuild or refresh the reference-image embeddings when necessary.

The study-oriented Search, Translate and Compare handlers rely on curated database fields and successful object matching. For new objects, provide the relevant fields (e.g., `result_search`, `text_original`, `result_translate`) and pairwise comparison entries as required. The included canned-product metadata does not contain translation text, so a separate object entry with translation fields is needed to exercise the database-based Translate handler.

This is a research prototype, not a general-purpose object interaction service. Controlled database content helps keep information consistent across study conditions; cloud-backed features have different dependencies and may incur API charges. Images and/or transcripts may be sent to OpenAI when those features are used.

## Troubleshooting

| Symptom | What to check |
| --- | --- |
| Unity compilation errors involving Jackknife | Add the upstream C# source files before building. |
| Server reports no video frames | Check the authorized ADB device, FFmpeg installation and headset mirroring. |
| No gaze data or no result on the headset | Check the IP address in NetworkSettings, local network connectivity, UDP ports and tracking permissions. |
| Address already in use (port 5005) | Stop the calibration program or another running server before starting the main server. |
| Incorrect gaze grounding | Recalibrate for the current user and check that the ridge model is being loaded. |
| Object not identified | Check the YOLOE category prompts, reference images and object metadata. |
| Cloud-backed actions fail | Check the OpenAI API key, Internet connectivity and model/API availability. |

## License

EmbleMR's own source code is released under the [MIT License](LICENSE). External code, model weights and dependencies remain subject to their respective licenses. The upstream Jackknife recognizer is distributed separately.

Participant research data, user-specific calibration files, generated logs and model weights are excluded from this repository.

## Citation

If you use EmbleMR in your research, please cite our associated CHI 2027 paper, *EmbleMR: Gaze-Gesture Multimodal Interaction with Real-World Objects in Mixed Reality*. Full bibliographic details will be added when available.
