# EmbleMR: Gaze-Gesture Multimodal Interaction with Real-World Objects in Mixed Reality

EmbleMR uses gaze to select a physical object and hand gestures to specify an action in mixed reality. It supports seven actions (*Search, Ask, Compare, Translate, Save, Anchor,* and *Capture*), as well as the UI and Voice baselines used in our comparative study.

## System architecture

The system consists of two programs that run together:

- **[Android XR application (Unity/C#)](unity-app/):** Runs on Samsung Galaxy XR. Tracks gaze, head pose and hand movements, recognizes gestures, handles user input, and renders spatial feedback and results.
- **[Mac/PC companion server (Python)](pc-server/):** Receives tracking and interaction events, obtains the headset's mirrored MR view via ADB and FFmpeg, and performs gaze-based object grounding, object recognition, depth estimation and action processing.

The headset and companion computer communicate over a local network (UDP ports 5005/5006 and HTTP port 5007), with results returned to the headset for rendering.

## Installation

### 1. Clone the repository

```bash
git clone https://github.com/gangtae-park/EmbleMR.git
cd EmbleMR
```

### 2. Set up the Android XR application

- Install **Unity 6000.4.0f1** with Android Build Support, SDK, NDK and OpenJDK.
- Open the `unity-app/` project in Unity Hub and select Android as the build target.
- Download the C# implementation of the [Jackknife gesture recognizer](https://github.com/ISUE/Jackknife) ([Taranta et al., 2017](https://doi.org/10.1145/3025453.3026002)) and place its source files in `unity-app/Assets/Scripts/Gestures/Jackknife/`. Jackknife is not included in this repository and is required to compile the project.
- Include `CalibrationScene.unity` (first) and `GazeGestureScene.unity` in the build.
- Enable ADB debugging and grant the necessary tracking and microphone permissions on the headset.

### 3. Set up the Mac/PC companion server

Requirements: **Python 3.10+**, ADB, FFmpeg, and an OpenAI API key for cloud-backed actions. The Python environment was tested on macOS (Apple Silicon).

On macOS, install ADB and FFmpeg using Homebrew:

```bash
brew install --cask android-platform-tools
brew install ffmpeg
```

From the repository root, install the Python dependencies:

```bash
cd pc-server
python3 -m venv .venv
source .venv/bin/activate
python -m pip install -r requirements.txt
export OPENAI_API_KEY="your-key-here"
```

Model weights are downloaded on first run. Internet access is required for model downloads and cloud-backed actions. Never commit your API key.

### 4. Configure the connection

1. Connect the headset and computer to the same trusted local network.
2. Set `serverIP` in [unity-app/Assets/Resources/NetworkSettings.asset](unity-app/Assets/Resources/NetworkSettings.asset) to the computer's local IP address.
3. Build and install the Unity application on the headset.
4. Connect the headset via ADB and verify that it is authorized:

```bash
adb devices
```

Allow incoming connections on the required ports if a firewall is enabled.

## Running EmbleMR

Run the following commands from `pc-server/` with the virtual environment activated. Keep the headset connected via ADB.

### 1. Gaze calibration

```bash
python calibration.py
```

Launch the headset application in `CalibrationScene`. Look at each of the nine calibration targets and complete the pinch-hold interaction. Complete the gaze evaluation if enabled.

Verify that `calibration_ridge_model.json` has been generated, then stop the calibration program before starting the main server. Both programs use UDP port 5005.

### 2. Start the main server

```bash
python app.py
```

The server loads the gaze-calibration model, perception models and object database, and displays the live headset view. Enter `GazeGestureScene` and begin interacting once the server is ready.

### 3. Researcher control panel (optional)

In a separate terminal, navigate to `pc-server/`, activate the same virtual environment and run:

```bash
python study_control.py
```

This panel controls study sessions and trial logging; it is not required for ordinary use.

## Object database

The public release contains three example objects rather than the complete study database. To add your own objects, update [`object_db/objects.json`](pc-server/object_db/objects.json), add reference images under `object_db/images/<object_id>/`, and adjust the YOLOE category prompts in [`vlm_pipeline/config.py`](pc-server/vlm_pipeline/config.py).

Database-based actions require the corresponding curated metadata (including translation text for Translate, which is not provided for the sample canned products). Cloud-backed actions may send images or transcripts to OpenAI.

## License

EmbleMR's own source code is released under the [MIT License](LICENSE). Third-party libraries and models, including Jackknife, retain their respective licenses. Participant data, calibration artifacts and model weights are not included.

## Citation

If you use EmbleMR in your research, please cite our associated CHI 2027 paper, *EmbleMR: Gaze-Gesture Multimodal Interaction with Real-World Objects in Mixed Reality*. Full bibliographic details will be added when available.

### Third-party reference

EmbleMR uses Jackknife for trajectory-based gesture recognition:

Eugene M. Taranta II, Amirreza Samiei, Mehran Maghoumi, Pooya Khaloo, Corey R. Pittman, and Joseph J. LaViola Jr. 2017. **Jackknife: A Reliable Recognizer with Few Samples and Many Modalities.** In *Proceedings of the 2017 CHI Conference on Human Factors in Computing Systems (CHI '17)*, 5850–5861. [DOI: 10.1145/3025453.3026002](https://doi.org/10.1145/3025453.3026002).
