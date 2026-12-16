//using Firebase;
//using Firebase.Analytics;
using UnityEngine;
using System.Globalization;
using System.Text;
using BeauUtil;
using FieldDay;
using FieldDay.SharedState;
using FieldDay.Systems;
using System;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Collections;

namespace WeatherStation {
//[System.Serializable]
[StructLayout(LayoutKind.Sequential)]
public struct LogGazeData
{
    public unsafe fixed float pos[3];
    public unsafe fixed float rot[4];

    public void Write(Vector3 pos, Quaternion rot) {
        unsafe {
            fixed(float* pPos = this.pos) {
                *(Vector3*) pPos = pos;
            }
            fixed (float* pRot = this.rot) {
                *(Quaternion*) pRot = rot;
            }
        }
    }
	
	/*public void WritePos(Vector3 pos) {
		unsafe {
            fixed(float* pPos = this.pos) {
                *(Vector3*) pPos = pos;
            }
        }
	}*/
}

public static class RunMode {
  public enum ApplicationRunMode {
    Device,
    Editor,
    Simulator
  }
  public static ApplicationRunMode Current {
    get {
      #if UNITY_EDITOR
      return UnityEngine.Device.Application.isEditor && !UnityEngine.Device.Application.isMobilePlatform ? ApplicationRunMode.Editor : ApplicationRunMode.Simulator;
      #else
      return ApplicationRunMode.Device;
      #endif
    }
  }
}

public class WSAnalytics : SharedStateComponent
{
	public static bool FirebaseEnabled { get; set; }
    public static int logVersion = 2;
    
	static string _DB_NAME = "WEATHER_STATION";

    [NonSerialized] float seconds_at_start = 0f;

    // OGD 1.0 enrichment state
    [NonSerialized] int m_SessionCount = 0;          // player_history
    [NonSerialized] int m_PuzzlesCompleted = 0;      // player_history

    // OGD 1.0 game_segment state. Both are read by SetGameSegment().
    [NonSerialized] string m_SegmentPuzzle = null;   // game_segment.puzzle
    [NonSerialized] string m_SegmentPhase = null;    // game_segment.phase
	
	OGD.OGDLog _ogdLog;
	
    [SerializeField]
	OGD.FirebaseConsts _firebase = default(OGD.FirebaseConsts);

	[SerializeField]
	bool _loggingEnabled = true;
    
    [SerializeField]
    string ServerURL;

    [NonSerialized] int _viewportDataCount = 0;
    const int MAX_VIEWPORT_DATA = 36;
    LogGazeData[] _viewportData = new LogGazeData[MAX_VIEWPORT_DATA];
	LogGazeData[] _leftHandData = new LogGazeData[MAX_VIEWPORT_DATA];
	LogGazeData[] _rightHandData = new LogGazeData[MAX_VIEWPORT_DATA];

    StringBuilder m_GazeBuilder = new StringBuilder(2048);
	StringBuilder m_RotBuilder = new StringBuilder(128);
	StringBuilder m_PosBuilder = new StringBuilder(128);
	
	[NonSerialized] private string m_HardwareId;

    void Awake()
    {
		OVRPlugin.systemDisplayFrequency = 90.0f;
		
        m_HardwareId = GenerateHardwareId();

        //Debug.Log("Starting analytics");
		OGD.OGDLogConsts c = new OGD.OGDLogConsts();
		c.AppId = _DB_NAME;
		c.AppVersion = UnityEngine.Application.version;
		c.ClientLogVersion = logVersion;
		_ogdLog = new OGD.OGDLog(c);

        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
		
		if(RunMode.Current != RunMode.ApplicationRunMode.Device) {
			_loggingEnabled = false;
		}
		
		_ogdLog.UseFirebase(_firebase);
        //_ogdLog.SetDebug(true);

        OGD.Core.Configure(ServerURL, _DB_NAME);
    }
	
	void OnDestroy()
	{
		if(_ogdLog != null)
		{
			_ogdLog.Dispose();
			_ogdLog = null;
		}
	}

    private void LogGazeGameState(Vector3 pos, Quaternion quat)
    {
		m_PosBuilder.Clear().Append("[").AppendNoAlloc(pos.x, 3).Append(',').AppendNoAlloc(pos.y, 3).Append(',').AppendNoAlloc(pos.z, 3).Append(',').Append("]");
		m_RotBuilder.Clear().Append("[").AppendNoAlloc(quat.x, 3).Append(',').AppendNoAlloc(quat.y, 3).Append(',').AppendNoAlloc(quat.z, 3).Append(',').AppendNoAlloc(quat.w, 3).Append("]");
		
        _ogdLog.GameStateParam("pos", m_PosBuilder.ToString());
        _ogdLog.GameStateParam("rot", m_RotBuilder.ToString());
    }

    #region Logging
	
	public void SetUserID(string code)
	{
		if(_loggingEnabled)
		{
			_ogdLog.SetUserId(code);
		}
	}
	
	void SetGameState()
	{		
        PlayerLocator player = Find.State<PlayerLocator>();
        SceneLoader scene = Find.State<SceneLoader>();
        
		if(player != null)
        {
            _ogdLog.BeginGameState();
            _ogdLog.GameStateParam("seconds_from_launch", UnityEngine.Time.time-seconds_at_start);
            _ogdLog.GameStateParam("level", scene.GetCurrentSceneIndex());
            _ogdLog.GameStateParam("location", player.IsInside ? "inside" : "outside");

            //level
            //location (inside or outside)
            //pos - headset
            //rot - headset
            
            Vector3 pos = Vector3.zero;
            Quaternion quat = Quaternion.identity;
            player.GetHeadTransform(out pos, out quat);
            LogGazeGameState(pos, quat);

            //highlighted objects (sub-array)
            //puzzles complete (sub-array)
            //puzzles incomplete (sub-array)

            _ogdLog.SubmitGameState();
        }
	}

	// OGD 1.0 game_segment: the active puzzle and the phase of work within it.
	//
	// `level` is deliberately NOT repeated here -- it is already written
	// per-event in game_state above (SetGameState: "level"). Duplicating a
	// game_state key into game_segment pays for the same value twice and buys
	// nothing; that is why the original `{level, puzzle, phase}` plan was wrong
	// quite apart from its cost, and why only `phase` is restored here.
	//
	// HISTORY. `phase` was dropped in the enrichment round to get the session
	// under the 20% data-growth gate (`{level, puzzle, phase}` measured
	// +22.55%). On 2026-12-16 David relaxed that gate -- "add whatever fields
	// are needed to get a good log" -- so `phase` is back. It is real new
	// information: without it, telling whether a click belongs to assembling a
	// puzzle or to testing the result means replaying the
	// start_puzzle / click_test_* / complete_puzzle sequence in order.
	//
	// A null field is omitted rather than sent as "null", so events logged
	// outside any puzzle pay nothing for these keys.
	void SetGameSegment()
	{
		if(m_SegmentPuzzle == null && m_SegmentPhase == null)
		{
			return;
		}

		_ogdLog.BeginGameSegment();
		if(m_SegmentPuzzle != null)
		{
			_ogdLog.GameSegmentParam("puzzle", m_SegmentPuzzle);
		}
		if(m_SegmentPhase != null)
		{
			_ogdLog.GameSegmentParam("phase", m_SegmentPhase);
		}
		_ogdLog.SubmitGameSegment();
	}

	void SetGameSegment(string puzzle)
	{
		if(puzzle == null)
		{
			return;
		}

		m_SegmentPuzzle = puzzle;
		SetGameSegment();
	}

	// OGD 1.0 player_history: cumulative counters not visible in-game.
	// Under schema v1.0 this module sends player_history once per request in the
	// upload header (OGDLog.BuildUploadHeader), not per event -- measured at
	// +2.80% for this game.
	void SetPlayerHistory()
	{
		_ogdLog.BeginUserData();
		_ogdLog.UserDataParam("sessions", m_SessionCount);
		_ogdLog.UserDataParam("puzzles_done", m_PuzzlesCompleted);
		_ogdLog.SubmitUserData();
	}
	
	public void LogSessionStart()
	{
		//Debug.Log("Session start");
        
		if(_loggingEnabled)
		{	
            seconds_at_start = UnityEngine.Time.time;
            m_SessionCount++;
			
            SetPlayerHistory();
            SetGameState();
			
			_ogdLog.ResetSessionId();
            _ogdLog.BeginEvent(OGD.OGDEvents.Meta.SessionLifecycle.SessionStarted, "session_start");
            _ogdLog.SubmitEvent();
        }
	}
	

	public void LogStartGame()
	{
        if(_loggingEnabled)
		{
            
			SetGameState();
            
			/*long sessionID = _ogdLog.GetSessionId();
			UnityEngine.Random.seed = (int)sessionID;
			RNG.Instance = new System.Random((int)sessionID);
			
			//RNG.Instance.
			
            _ogdLog.BeginEvent(OGD.OGDEvents.Meta.SessionLifecycle.SessionReset, "device_identifier");
            _ogdLog.EventParam("hardware_uuid", m_HardwareId);
            _ogdLog.SubmitEvent();*/
			
            _ogdLog.BeginEvent(OGD.OGDEvents.Meta.ApplicationLifecycle.ApplicationLaunched, "game_start");
            _ogdLog.SubmitEvent();
        }
	}
	
	public void LogLevelComplete()
	{
        if(_loggingEnabled)
		{
			SetGameState();
			
            _ogdLog.BeginEvent(OGD.OGDEvents.Segmentation.ExclusiveTopologicalSegments.EndSegmentLevel, "level_complete");
            _ogdLog.SubmitEvent();

        }
	}

    public void LogHeadsetOn()
    {
		if(_loggingEnabled)
		{
            //seconds_at_start = UnityEngine.Time.time;
            SetGameState();
			
			_ogdLog.BeginEvent(OGD.OGDEvents.Meta.ApplicationLifecycle.ApplicationForegrounded, "headset_on");
			_ogdLog.SubmitEvent();

		}
    }
	
	public void LogHeadsetOff()
    {
		if(_loggingEnabled)
		{
			SetGameState();
			
			_ogdLog.BeginEvent(OGD.OGDEvents.Meta.ApplicationLifecycle.ApplicationBackgrounded, "headset_off");
			_ogdLog.SubmitEvent();

		}
    }

    public void LogGrabGesture(bool left, Vector3 pos, Quaternion quat)
    {
        if(_loggingEnabled)
		{
			SetGameState();
			
			//m_PosBuilder.Clear().Append("[").AppendNoAlloc(pos.x, 3).Append(',').AppendNoAlloc(pos.y, 3).Append(',').AppendNoAlloc(pos.z, 3).Append(',').Append("]");
			//m_RotBuilder.Clear().Append("[").AppendNoAlloc(quat.x, 3).Append(',').AppendNoAlloc(quat.y, 3).Append(',').AppendNoAlloc(quat.z, 3).Append(',').AppendNoAlloc(quat.w, 3).Append("]");
            m_PosBuilder.Clear().Append("[").AppendNoAlloc(pos.x, 3).Append(',').AppendNoAlloc(pos.y, 3).Append(',').AppendNoAlloc(pos.z, 3).Append(',').Append("]");
		    m_RotBuilder.Clear().Append("[").AppendNoAlloc(quat.x, 3).Append(',').AppendNoAlloc(quat.y, 3).Append(',').AppendNoAlloc(quat.z, 3).Append(',').AppendNoAlloc(quat.w, 3).Append("]");
		
            _ogdLog.BeginEvent(OGD.OGDEvents.PlayerAction.PuzzleConstructedResponse.PickUpObject, "grab_gesture");
            _ogdLog.EventParam("pos", m_PosBuilder.ToString());
            _ogdLog.EventParam("rot", m_RotBuilder.ToString());
            _ogdLog.EventParam("hand", left ? "LEFT" : "RIGHT");
            _ogdLog.SubmitEvent();
        }
    }

    public void LogGrabRelease(bool left, Vector3 pos, Quaternion quat)
    {
        if(_loggingEnabled)
		{
			SetGameState();
			
			//m_PosBuilder.Clear().Append("[").AppendNoAlloc(pos.x, 3).Append(',').AppendNoAlloc(pos.y, 3).Append(',').AppendNoAlloc(pos.z, 3).Append(',').Append("]");
			//m_RotBuilder.Clear().Append("[").AppendNoAlloc(quat.x, 3).Append(',').AppendNoAlloc(quat.y, 3).Append(',').AppendNoAlloc(quat.z, 3).Append(',').AppendNoAlloc(quat.w, 3).Append("]");
            m_PosBuilder.Clear().Append("[").AppendNoAlloc(pos.x, 3).Append(',').AppendNoAlloc(pos.y, 3).Append(',').AppendNoAlloc(pos.z, 3).Append(',').Append("]");
		    m_RotBuilder.Clear().Append("[").AppendNoAlloc(quat.x, 3).Append(',').AppendNoAlloc(quat.y, 3).Append(',').AppendNoAlloc(quat.z, 3).Append(',').AppendNoAlloc(quat.w, 3).Append("]");
		
            _ogdLog.BeginEvent(OGD.OGDEvents.PlayerAction.PuzzleConstructedResponse.PlaceObjectValid, "grab_release");
            _ogdLog.EventParam("pos", m_PosBuilder.ToString());
            _ogdLog.EventParam("rot", m_RotBuilder.ToString());
            _ogdLog.EventParam("hand", left ? "LEFT" : "RIGHT");
            _ogdLog.SubmitEvent();
        }
    }

    public void LogAudioStarted(string id, string type, string speaker)
    {
        if(_loggingEnabled)
		{
			SetGameState();
			
            _ogdLog.BeginEvent(OGD.OGDEvents.NarrativeCommunication.Dialog.StartDialog, "dialog_audio_start");
            _ogdLog.EventParam("dialog_id", id);
            _ogdLog.EventParam("dialog_type", type);
            _ogdLog.EventParam("speaker", speaker);
            _ogdLog.SubmitEvent();
        }
    }

    public void LogAudioComplete(string id, string type, string speaker)
    {
        if(_loggingEnabled)
		{
			SetGameState();
			
            _ogdLog.BeginEvent(OGD.OGDEvents.NarrativeCommunication.Dialog.CompleteDialog, "dialog_audio_end");
            _ogdLog.EventParam("dialog_id", id);
            _ogdLog.EventParam("dialog_type", type);
            _ogdLog.EventParam("speaker", speaker);
            _ogdLog.SubmitEvent();
        }
    }

    public void LogObjectHighlighted(string name, bool isNormal)
    {
        if(_loggingEnabled)
		{
			SetGameState();

            _ogdLog.BeginEvent(OGD.OGDEvents.SystemAction.InformationVisibility.RevealInformation, "object_highlighted");
            _ogdLog.EventParam("highlight_object", name);
            _ogdLog.EventParam("highlight_type", isNormal ? "OBJECT" : "DESTINATION");
            _ogdLog.SubmitEvent();
        }	
    }

    public void LogObjectUnhighlighted(string name, bool isNormal)
    {
        if(_loggingEnabled)
		{
			SetGameState();
            
            _ogdLog.BeginEvent(OGD.OGDEvents.SystemAction.InformationVisibility.ConcealInformation, "object_unhighlighted");
            _ogdLog.EventParam("highlight_object", name);
            _ogdLog.EventParam("highlight_type", isNormal ? "OBJECT" : "DESTINATION");
            _ogdLog.SubmitEvent();
        }	
    }
    
    public void LogArgoHelp(bool left)
    {
        if(_loggingEnabled)
		{
			SetGameState();
			
            _ogdLog.BeginEvent(OGD.OGDEvents.NarrativeCommunication.Hinting.RequestHint, "click_argo_help");
            _ogdLog.EventParam("hand", left ? "LEFT" : "RIGHT");
            _ogdLog.SubmitEvent();
        }
    }

    public void LogArgoFun(bool left)
    {
        if(_loggingEnabled)
		{
			SetGameState();
			
            _ogdLog.BeginEvent(OGD.OGDEvents.NarrativeCommunication.Hinting.StartHint, "click_argo_funfact");
            _ogdLog.EventParam("hand", left ? "LEFT" : "RIGHT");
            _ogdLog.SubmitEvent();
        }
    }

    public void LogGrabStationHandle(bool left)
    {
        if(_loggingEnabled)
        {
            SetGameState();

            _ogdLog.BeginEvent(OGD.OGDEvents.PlayerAction.PuzzleConstructedResponse.PickUpObject, "grab_station_handle");
            _ogdLog.EventParam("hand", left ? "LEFT" : "RIGHT");
            _ogdLog.SubmitEvent();
        }
    }

    public void LogReleaseStationHandle(bool left)
    {
        if(_loggingEnabled)
        {
            SetGameState();

            _ogdLog.BeginEvent(OGD.OGDEvents.PlayerAction.PuzzleConstructedResponse.PlaceObjectValid, "release_station_handle");
            _ogdLog.EventParam("hand", left ? "LEFT" : "RIGHT");
            _ogdLog.SubmitEvent();
        }
    }

    public void LogGrabWorkBenchHandle(bool left, float height)
    {
        if(_loggingEnabled)
        {
            SetGameState();

            _ogdLog.BeginEvent(OGD.OGDEvents.PlayerAction.PuzzleConstructedResponse.PickUpObject, "grab_workbench_handle");
            _ogdLog.EventParam("start_height", height);
            _ogdLog.EventParam("hand", left ? "LEFT" : "RIGHT");
            _ogdLog.SubmitEvent();
        }
    }

    public void LogReleaseWorkBenchHandle(bool left, float height)
    {
        if(_loggingEnabled)
        {
            SetGameState();

            _ogdLog.BeginEvent(OGD.OGDEvents.PlayerAction.PuzzleConstructedResponse.PlaceObjectValid, "release_workbench_handle");
            _ogdLog.EventParam("end_height", height);
            _ogdLog.EventParam("hand", left ? "LEFT" : "RIGHT");
            _ogdLog.SubmitEvent();
        }
    }

    public void LogTestUplink(bool left, int sceneIndex)
    {
        if(_loggingEnabled)
        {
            // Testing the build is the puzzle's second phase.
            if(m_SegmentPuzzle != null && m_SegmentPhase != "TEST")
            {
                m_SegmentPhase = "TEST";
                SetGameSegment();
            }
            SetGameState();

            string stationName = "";
            if(sceneIndex == 0)
            {
                stationName = "WEST";
            }
            else if(sceneIndex == 1)
            {
                stationName = "NORTHWEST";
            }
            else if(sceneIndex == 2)
            {
                stationName = "SOUTH";
            }

            _ogdLog.BeginEvent(OGD.OGDEvents.PlayerAction.PointAndClick.UseObject, "click_test_uplink");
            _ogdLog.EventParam("station_name", stationName);
            _ogdLog.EventParam("hand", left ? "LEFT" : "RIGHT");
            _ogdLog.SubmitEvent();
        }
    }

    public void LogGrabTrash(bool left, float angle)
    {
        if(_loggingEnabled)
        {
            SetGameState();

            _ogdLog.BeginEvent(OGD.OGDEvents.PlayerAction.PuzzleConstructedResponse.PickUpObject, "grab_trash");
            _ogdLog.EventParam("start_angle", angle);
            _ogdLog.EventParam("hand", left ? "LEFT" : "RIGHT");
            _ogdLog.SubmitEvent();
        }
    }

    public void LogReleaseTrash(bool left, float angle)
    {
        if(_loggingEnabled)
        {
            SetGameState();

            _ogdLog.BeginEvent(OGD.OGDEvents.PlayerAction.PuzzleConstructedResponse.PlaceObjectValid, "release_trash");
            _ogdLog.EventParam("end_angle", angle);
            _ogdLog.EventParam("hand", left ? "LEFT" : "RIGHT");
            _ogdLog.SubmitEvent();
        }
    }

    public void LogGrabPuzzleObject(bool left, string objectName)
    {
        if(_loggingEnabled)
        {
            SetGameState();

            _ogdLog.BeginEvent(OGD.OGDEvents.PlayerAction.PuzzleConstructedResponse.PickUpObject, "grab_puzzle_object");
            _ogdLog.EventParam("object", objectName);
            _ogdLog.EventParam("hand", left ? "LEFT" : "RIGHT");
            _ogdLog.SubmitEvent();
        }
    }

    public void LogReleasePuzzleObject(bool left, string objectName, Vector3 pos, Quaternion quat)
    {
        if(_loggingEnabled)
        {
            SetGameState();

            m_PosBuilder.Clear().Append("[").AppendNoAlloc(pos.x, 3).Append(',').AppendNoAlloc(pos.y, 3).Append(',').AppendNoAlloc(pos.z, 3).Append(',').Append("]");
		    m_RotBuilder.Clear().Append("[").AppendNoAlloc(quat.x, 3).Append(',').AppendNoAlloc(quat.y, 3).Append(',').AppendNoAlloc(quat.z, 3).Append(',').AppendNoAlloc(quat.w, 3).Append("]");
		
            _ogdLog.BeginEvent(OGD.OGDEvents.PlayerAction.PuzzleConstructedResponse.PlaceObjectValid, "release_puzzle_object");
            _ogdLog.EventParam("object", objectName);
            _ogdLog.EventParam("pos", m_PosBuilder.ToString());
            _ogdLog.EventParam("rot", m_RotBuilder.ToString());
            _ogdLog.EventParam("hand", left ? "LEFT" : "RIGHT");
            _ogdLog.SubmitEvent();
        }
    }

    //left param is tricky here...
    public void LogPlacePuzzleObject(bool left, string objectName, string destination)
    {
        if(_loggingEnabled)
        {
            SetGameState();

            _ogdLog.BeginEvent(OGD.OGDEvents.PlayerAction.PuzzleConstructedResponse.PlaceObjectValid, "place_puzzle_object");
            _ogdLog.EventParam("object", objectName);
            _ogdLog.EventParam("destination", destination);
            _ogdLog.EventParam("hand", left ? "LEFT" : "RIGHT");
            _ogdLog.SubmitEvent();
        }
    }

    //todo hook up still...
    public void LogPlaceArgoToSled(bool left)
    {
        if(_loggingEnabled)
        {
            SetGameState();

            _ogdLog.BeginEvent(OGD.OGDEvents.PlayerAction.PuzzleConstructedResponse.PlaceObjectValid, "place_argo_to_sled");
            _ogdLog.EventParam("hand", left ? "LEFT" : "RIGHT");
            _ogdLog.SubmitEvent();
        }
    }

    public void LogDiscardObject( string objectName)
    {
        if(_loggingEnabled)
        {
            SetGameState();

            _ogdLog.BeginEvent(OGD.OGDEvents.PlayerAction.ResourceManagement.DiscardResource, "discard_object");
            _ogdLog.EventParam("object", objectName);
            _ogdLog.SubmitEvent();
        }
    }

    public void LogLocationTransition(string locationName)
    {
        if(_loggingEnabled)
        {
            SetGameState();

            _ogdLog.BeginEvent(OGD.OGDEvents.PlayerAction.Navigation.EnterArea, "location_transition");
            _ogdLog.EventParam("to", locationName);
            _ogdLog.SubmitEvent();
        }
    }

    public void LogStartPuzzle(string puzzleName)
    {
        if(_loggingEnabled)
        {
            // A puzzle opens in its assembly phase.
            m_SegmentPuzzle = puzzleName;
            m_SegmentPhase = "ASSEMBLE";
            SetGameSegment();
            SetGameState();

            _ogdLog.BeginEvent(OGD.OGDEvents.Segmentation.NonExclusiveSegments.StartSegmentQuestObjective, "start_puzzle");
            _ogdLog.EventParam("puzzle", puzzleName);
            _ogdLog.SubmitEvent();
        }
    }

    public void LogCompletePuzzle(string puzzleName)
    {
        if(_loggingEnabled)
        {
            m_PuzzlesCompleted++;
            SetPlayerHistory();
            // The completing event still belongs to the puzzle, so mark the
            // phase COMPLETE before submitting and clear the segment after.
            m_SegmentPhase = "COMPLETE";
            SetGameSegment();
            SetGameState();

            _ogdLog.BeginEvent(OGD.OGDEvents.Segmentation.NonExclusiveSegments.EndSegmentQuestObjective, "complete_puzzle");
            _ogdLog.EventParam("puzzle", puzzleName);
            _ogdLog.SubmitEvent();

            m_SegmentPuzzle = null;
            m_SegmentPhase = null;
        }
    }

    public void LogGrabSolarHandle(bool left, float startAngle, int greenBars)
    {
        if(_loggingEnabled)
        {
            SetGameState();

            _ogdLog.BeginEvent(OGD.OGDEvents.PlayerAction.PuzzleConstructedResponse.PickUpObject, "grab_solar_handle");
            _ogdLog.EventParam("start_angle", startAngle);
            _ogdLog.EventParam("start_alignment", greenBars);
            _ogdLog.EventParam("hand", left ? "LEFT" : "RIGHT");
            _ogdLog.SubmitEvent();
        }
    }

    public void LogReleaseSolarHandle(bool left, float endAngle, int greenBars)
    {
        if(_loggingEnabled)
        {
            SetGameState();

            _ogdLog.BeginEvent(OGD.OGDEvents.PlayerAction.PuzzleConstructedResponse.PlaceObjectValid, "release_solar_handle");
            _ogdLog.EventParam("end_angle", endAngle);
            _ogdLog.EventParam("end_alignment", greenBars);
            _ogdLog.EventParam("hand", left ? "LEFT" : "RIGHT");
            _ogdLog.SubmitEvent();
        }
    }

    public void LogGrabDoorHandle(bool left, float startAngle)
    {
        if(_loggingEnabled)
        {
            SetGameState();

            _ogdLog.BeginEvent(OGD.OGDEvents.PlayerAction.PuzzleConstructedResponse.PickUpObject, "grab_logger_handle");
            _ogdLog.EventParam("start_angle", startAngle);
            _ogdLog.EventParam("hand", left ? "LEFT" : "RIGHT");
            _ogdLog.SubmitEvent();
        }
    }

    public void LogReleaseDoorHandle(bool left, float endAngle)
    {
        if(_loggingEnabled)
        {
            SetGameState();

            _ogdLog.BeginEvent(OGD.OGDEvents.PlayerAction.PuzzleConstructedResponse.PlaceObjectValid, "release_logger_handle");
            _ogdLog.EventParam("end_angle", endAngle);
            _ogdLog.EventParam("hand", left ? "LEFT" : "RIGHT");
            _ogdLog.SubmitEvent();
        }
    }

    public void LogGrabDataPuck(bool left, string shape)
    {
        if(_loggingEnabled)
        {
            SetGameState();

            _ogdLog.BeginEvent(OGD.OGDEvents.PlayerAction.PuzzleConstructedResponse.PickUpObject, "grab_data_puck");
            _ogdLog.EventParam("puck_shape", shape);
            _ogdLog.EventParam("hand", left ? "LEFT" : "RIGHT");
            _ogdLog.SubmitEvent();
        }
    }

    public void LogReleaseDataPuck(bool left, string shape, Vector3 pos, Quaternion quat)
    {
        if(_loggingEnabled)
        {
            SetGameState();

            m_PosBuilder.Clear().Append("[").AppendNoAlloc(pos.x, 3).Append(',').AppendNoAlloc(pos.y, 3).Append(',').AppendNoAlloc(pos.z, 3).Append(',').Append("]");
		    m_RotBuilder.Clear().Append("[").AppendNoAlloc(quat.x, 3).Append(',').AppendNoAlloc(quat.y, 3).Append(',').AppendNoAlloc(quat.z, 3).Append(',').AppendNoAlloc(quat.w, 3).Append("]");
		
            _ogdLog.BeginEvent(OGD.OGDEvents.PlayerAction.PuzzleConstructedResponse.PlaceObjectValid, "release_data_puck");
            _ogdLog.EventParam("puck_shape", shape);
            _ogdLog.EventParam("pos", m_PosBuilder.ToString());
            _ogdLog.EventParam("rot", m_RotBuilder.ToString());
            _ogdLog.EventParam("hand", left ? "LEFT" : "RIGHT");
            _ogdLog.SubmitEvent();
        }
    }

    public void LogPlaceDataPuck(bool left, string objectName)
    {
        if(_loggingEnabled)
        {
            SetGameState();

            _ogdLog.BeginEvent(OGD.OGDEvents.PlayerAction.PuzzleConstructedResponse.PlaceObjectValid, "place_data_puck");
            _ogdLog.EventParam("puck_shape", objectName);
            _ogdLog.EventParam("hand", left ? "LEFT" : "RIGHT");
            _ogdLog.SubmitEvent();
        }
    }

    public void LogRotateDrawer(bool left)
    {
        if(_loggingEnabled)
        {
            SetGameState();

            _ogdLog.BeginEvent(OGD.OGDEvents.PlayerAction.PointAndClick.ActivateObject, "click_rotate_drawer");
            //todo add drawer contents
            _ogdLog.EventParam("hand", left ? "LEFT" : "RIGHT");
            _ogdLog.SubmitEvent();
        }
    }

    public void LogGrabPropeller(bool left, string shape)
    {
        if(_loggingEnabled)
        {
            SetGameState();

            _ogdLog.BeginEvent(OGD.OGDEvents.PlayerAction.PuzzleConstructedResponse.PickUpObject, "grab_propeller");
            _ogdLog.EventParam("propeller_shape", shape);
            _ogdLog.EventParam("hand", left ? "LEFT" : "RIGHT");
            _ogdLog.SubmitEvent();
        }
    }

    public void LogPlacePropeller(bool left, string shape)
    {
        if(_loggingEnabled)
        {
            SetGameState();

            _ogdLog.BeginEvent(OGD.OGDEvents.PlayerAction.PuzzleConstructedResponse.PlaceObjectValid, "place_propeller");
            _ogdLog.EventParam("propeller_shape", shape);
            _ogdLog.EventParam("hand", left ? "LEFT" : "RIGHT");
            _ogdLog.SubmitEvent();
        }
    }

    public void LogReleasePropeller(bool left, string shape, Vector3 pos, Quaternion quat)
    {
        if(_loggingEnabled)
        {
            SetGameState();
            
            m_PosBuilder.Clear().Append("[").AppendNoAlloc(pos.x, 3).Append(',').AppendNoAlloc(pos.y, 3).Append(',').AppendNoAlloc(pos.z, 3).Append(',').Append("]");
		    m_RotBuilder.Clear().Append("[").AppendNoAlloc(quat.x, 3).Append(',').AppendNoAlloc(quat.y, 3).Append(',').AppendNoAlloc(quat.z, 3).Append(',').AppendNoAlloc(quat.w, 3).Append("]");
		
            _ogdLog.BeginEvent(OGD.OGDEvents.PlayerAction.PuzzleConstructedResponse.PlaceObjectValid, "release_propeller");
            //todo - add propeller shape
            _ogdLog.EventParam("propeller_shape", shape);
            _ogdLog.EventParam("pos", m_PosBuilder.ToString());
            _ogdLog.EventParam("rot", m_RotBuilder.ToString());
            _ogdLog.EventParam("hand", left ? "LEFT" : "RIGHT");
            _ogdLog.SubmitEvent();
        }
    }

    public void LogGrabBatteryComponent(bool left, string shape)
    {
        if(_loggingEnabled)
        {
            SetGameState();

            _ogdLog.BeginEvent(OGD.OGDEvents.PlayerAction.PuzzleConstructedResponse.PickUpObject, "grab_battery_component");
            _ogdLog.EventParam("battery_shape", shape);
            _ogdLog.EventParam("hand", left ? "LEFT" : "RIGHT");
            _ogdLog.SubmitEvent();
        }
    }

    public void LogPlaceBatteryComponent(bool left, string shape)
    {
        if(_loggingEnabled)
        {
            SetGameState();

            _ogdLog.BeginEvent(OGD.OGDEvents.PlayerAction.PuzzleConstructedResponse.PlaceObjectValid, "place_battery_component");
            _ogdLog.EventParam("battery_shape", shape);
            _ogdLog.EventParam("hand", left ? "LEFT" : "RIGHT");
            _ogdLog.SubmitEvent();
        }
    }

    public void LogReleaseBatteryComponent(bool left, string shape, Vector3 pos, Quaternion quat)
    {
        if(_loggingEnabled)
        {
            SetGameState();
            
            m_PosBuilder.Clear().Append("[").AppendNoAlloc(pos.x, 3).Append(',').AppendNoAlloc(pos.y, 3).Append(',').AppendNoAlloc(pos.z, 3).Append(',').Append("]");
		    m_RotBuilder.Clear().Append("[").AppendNoAlloc(quat.x, 3).Append(',').AppendNoAlloc(quat.y, 3).Append(',').AppendNoAlloc(quat.z, 3).Append(',').AppendNoAlloc(quat.w, 3).Append("]");
		
            _ogdLog.BeginEvent(OGD.OGDEvents.PlayerAction.PuzzleConstructedResponse.PlaceObjectValid, "release_battery_component");
            //todo - add propeller shape
            _ogdLog.EventParam("battery_shape", shape);
            _ogdLog.EventParam("pos", m_PosBuilder.ToString());
            _ogdLog.EventParam("rot", m_RotBuilder.ToString());
            _ogdLog.EventParam("hand", left ? "LEFT" : "RIGHT");
            _ogdLog.SubmitEvent();
        }
    }

    public void LogClickTemperatureComponent(bool left, int buttonPosition, string oldShape, string newShape)
    {
        if(_loggingEnabled)
        {
            SetGameState();

            _ogdLog.BeginEvent(OGD.OGDEvents.PlayerAction.PointAndClick.ChangeObjectState, "click_cycle_temperature_component");
            _ogdLog.EventParam("button_position", buttonPosition);
            _ogdLog.EventParam("old_shape", oldShape);
            _ogdLog.EventParam("new_shape", newShape);
            _ogdLog.EventParam("hand", left ? "LEFT" : "RIGHT");
            _ogdLog.SubmitEvent();
        }
    }

    public void LogEpilogueStart()
    {
        if(_loggingEnabled)
        {
            SetGameState();

            _ogdLog.BeginEvent(OGD.OGDEvents.NarrativeCommunication.Narration.EnterNarration, "epilogue_start");
            _ogdLog.SubmitEvent();
        }
    }

    //when to do this?
    public void LogEpilogueEnd()
    {
        if(_loggingEnabled)
        {
            SetGameState();

            _ogdLog.BeginEvent(OGD.OGDEvents.NarrativeCommunication.Narration.ExitNarration, "epilogue_end");
            _ogdLog.SubmitEvent();
        }
    }

    public void LogBatteryBoxOpen()
    {
        if(_loggingEnabled)
        {
            SetGameState();

            _ogdLog.BeginEvent(OGD.OGDEvents.PlayerAction.PointAndClick.ActivateObject, "battery_box_open");
            _ogdLog.SubmitEvent();
        }
    }

    public void LogBatteryBoxClose()
    {
        if(_loggingEnabled)
        {
            SetGameState();

            _ogdLog.BeginEvent(OGD.OGDEvents.PlayerAction.PointAndClick.ActivateObject, "battery_box_close");
            _ogdLog.SubmitEvent();
        }
    }

    public void LogTestPropeller(bool left, bool isCorrect, string shape)
    {
        if(_loggingEnabled)
        {
            // Testing the build is the puzzle's second phase.
            if(m_SegmentPuzzle != null && m_SegmentPhase != "TEST")
            {
                m_SegmentPhase = "TEST";
                SetGameSegment();
            }
            SetGameState();

            _ogdLog.BeginEvent(OGD.OGDEvents.PlayerAction.PointAndClick.UseObject, "click_test_propeller");
            _ogdLog.EventParam("propeller_shape", shape);
            _ogdLog.EventParam("is_correct", isCorrect);
            _ogdLog.EventParam("hand", left ? "LEFT" : "RIGHT");
            _ogdLog.SubmitEvent();
        }
    }

	public unsafe bool LogGaze(Vector3 p, Quaternion q, uint gazeLogFrameCount, bool sendToServer=false)//, string scene)
	{
		if(_loggingEnabled)
		{
			if(_viewportDataCount < MAX_VIEWPORT_DATA)
			{
                PlayerHandRig hands = Find.State<PlayerHandRig>();

                _viewportData[_viewportDataCount].Write(p, q);
                //_viewportData[_viewportDataCount].rot = (q.x.ToString("F3")+","+q.y.ToString("F3")+","+q.z.ToString("F3")+","+q.w.ToString("F3"));
				
				Vector3 leftPos = Vector3.zero;
				Quaternion leftRot = Quaternion.identity;;
				
				hands.GetHandTransform(true, out leftPos, out leftRot);
                _leftHandData[_viewportDataCount].Write(leftPos, leftRot);
				
				Vector3 rightPos = Vector3.zero;;
                Quaternion rightRot = Quaternion.identity;
				
				hands.GetHandTransform(false, out rightPos, out rightRot);
                _rightHandData[_viewportDataCount].Write(rightPos, rightRot);

				_viewportDataCount++;
			}
			else
			{
				sendToServer = true;
			}

            if(sendToServer)
            {
                WriteGazeData(m_GazeBuilder, "gaze_data_package", _viewportData, _viewportDataCount);
                //Debug.Log(gazeLogFrameCount);
                //Debug.Log(_viewportDataCount);
                //Debug.Log(m_GazeBuilder);
                SetGameState();
                _ogdLog.Log("viewport_data", m_GazeBuilder);

                WriteGazeData(m_GazeBuilder, "left_hand_data_package", _leftHandData, _viewportDataCount);
				SetGameState();
                //Debug.Log(m_GazeBuilder);
                _ogdLog.Log("left_hand_data", m_GazeBuilder);

                WriteGazeData(m_GazeBuilder, "right_hand_data_package", _rightHandData, _viewportDataCount);
				SetGameState();
                //Debug.Log(m_GazeBuilder);
                _ogdLog.Log("right_hand_data", m_GazeBuilder);

                _viewportDataCount = 0;
				return true;
            }
		}
		
		return false;
		/*if (FirebaseEnabled)
        {
            FirebaseAnalytics.LogEvent(FirebaseAnalytics.EventLevelStart, new Parameter(FirebaseAnalytics.ParameterLevelName, "antarctica"), new Parameter("start", UnityEngine.Time.time-seconds_at_start));
                //new Parameter("app_version", logVersion));
        }	*/
	}

    static private unsafe void WriteGazeData(StringBuilder sb, string paramName, LogGazeData[] data, int count) {
        sb.Clear().Append("{\"").Append(paramName).Append("\":\"[");
        if (count > 0) {
            for (int i = 0; i < count; i++) {
                AppendGazeFrame(sb, data[i]);
                sb.Append(',');
            }
        }
        sb.Length--; // eliminate last comma
        sb.Append("]\"}");
    }

    static private unsafe void AppendGazeFrame(StringBuilder sb, LogGazeData data) {
        sb.Append("{\\\"pos\\\":[").AppendNoAlloc(data.pos[0], 3).Append(',').AppendNoAlloc(data.pos[1], 3).Append(',').AppendNoAlloc(data.pos[2], 3).Append(']')
            .Append(",\\\"rot\\\":[").AppendNoAlloc(data.rot[0], 3).Append(',').AppendNoAlloc(data.rot[1], 3).Append(',').AppendNoAlloc(data.rot[2], 3).Append(',').AppendNoAlloc(data.rot[3], 3).Append("]}");
    }

    public void LogGazeBegin(string object_id)
    {
        if(_loggingEnabled)
		{
			//Debug.Log("Gaze begin: " + object_id);
			
			SetGameState();
				
            _ogdLog.BeginEvent(OGD.OGDEvents.PlayerAction.PointAndClick.InspectObject, "gaze_object_begin");
            _ogdLog.EventParam("object_id", object_id);
            _ogdLog.SubmitEvent();
        }
    }

    public void LogGazeEnd(string object_id)
    {
        if(_loggingEnabled)
		{
			//Debug.Log("Gaze end: " + object_id);
			
			SetGameState();
			
            _ogdLog.BeginEvent(OGD.OGDEvents.PlayerAction.PointAndClick.InspectObject, "gaze_object_end");
            _ogdLog.EventParam("object_id", object_id);
            _ogdLog.SubmitEvent();

        }
    }

    static private unsafe string GenerateHardwareId() {
        using (SHA256 sha = SHA256.Create()) {
            byte[] nameData = sha.ComputeHash(Encoding.UTF8.GetBytes(_DB_NAME));
            byte[] hashData = sha.ComputeHash(Encoding.UTF8.GetBytes(SystemInfo.deviceUniqueIdentifier));
            StringBuilder sb = new StringBuilder(64);
            for(int i = 0; i < hashData.Length; i++) {
                sb.Append((nameData[i] ^ hashData[i]).ToString("x2"));
            }
            return sb.ToString();
        }
    }

    #endregion // Logging
}
}
