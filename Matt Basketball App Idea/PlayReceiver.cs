using UnityEngine;
using System;
using System.Collections;
using System.Collections.Generic;

/// <summary>
/// Attach this script to an empty GameObject named "PlayReceiver" in your Unity scene.
/// It receives play JSON from the web app via SendMessage and animates player GameObjects.
///
/// SETUP:
/// 1. Create an empty GameObject, name it exactly "PlayReceiver"
/// 2. Attach this script to it
/// 3. Assign your 5 player GameObjects to the Players array in the Inspector
/// 4. Set CourtMin / CourtMax to match your 3D court's world-space bounds
///    - CourtMin = bottom-left corner (where normalized 0,0 maps to)
///    - CourtMax = top-right corner (where normalized 1,1 maps to)
/// </summary>
public class PlayReceiver : MonoBehaviour
{
    [Header("Player References (assign in Inspector, index 0 = Player 1)")]
    public Transform[] Players = new Transform[5];

    [Header("Court World-Space Bounds")]
    [Tooltip("World position that normalized (0,0) maps to — bottom-left of half court")]
    public Vector3 CourtMin = new Vector3(-7f, 0f, 0f);

    [Tooltip("World position that normalized (1,1) maps to — top-right of half court")]
    public Vector3 CourtMax = new Vector3(7f, 0f, 14f);

    [Header("Animation Settings")]
    public float DefaultMoveSpeed = 4f;
    public float BallPassSpeed = 12f;

    [Header("Optional — Ball Object")]
    public Transform Ball;

    // Internal state
    private PlayData currentPlay;
    private List<Coroutine> activeRoutines = new List<Coroutine>();
    private bool isPlaying = false;

    // ─── JSON Data Classes ───
    // These mirror the JSON structure exported by the web app

    [Serializable]
    public class PlayData
    {
        public string playName;
        public float duration;
        public PlayerInfo[] players;
        public ActionInfo[] actions;
    }

    [Serializable]
    public class PlayerInfo
    {
        public int playerId;
        public float[] position; // [normalizedX, normalizedY]
    }

    [Serializable]
    public class ActionInfo
    {
        public string type;       // playerRun, passBall, setPick, shoot
        public float[] startPos;  // [normX, normY]
        public float[] endPos;    // [normX, normY]
        public int? playerId;
        public float startTime;
        public float duration;
    }

    /// <summary>
    /// Called from JavaScript via:
    ///   unityInstance.SendMessage('PlayReceiver', 'ReceivePlay', jsonString);
    /// </summary>
    public void ReceivePlay(string json)
    {
        Debug.Log("[PlayReceiver] Received play JSON: " + json);

        try
        {
            currentPlay = JsonUtility.FromJson<PlayData>(json);
        }
        catch (Exception e)
        {
            Debug.LogError("[PlayReceiver] Failed to parse JSON: " + e.Message);
            return;
        }

        // Stop any running animation
        StopPlay();

        // Position players at their starting spots
        SetupPlayers();

        // Run the play
        StartCoroutine(ExecutePlay());
    }

    /// <summary>
    /// Converts normalized court coordinates (0-1) to world position.
    /// Web app uses: 0,0 = bottom-left, 1,1 = top-right
    /// </summary>
    private Vector3 NormalizedToWorld(float normX, float normY)
    {
        return new Vector3(
            Mathf.Lerp(CourtMin.x, CourtMax.x, normX),
            CourtMin.y, // keep Y (up) constant on the floor
            Mathf.Lerp(CourtMin.z, CourtMax.z, normY)
        );
    }

    private void SetupPlayers()
    {
        if (currentPlay.players == null) return;

        foreach (var p in currentPlay.players)
        {
            int idx = p.playerId - 1; // playerId is 1-based
            if (idx >= 0 && idx < Players.Length && Players[idx] != null)
            {
                Vector3 worldPos = NormalizedToWorld(p.position[0], p.position[1]);
                Players[idx].position = worldPos;
            }
        }
    }

    private void StopPlay()
    {
        foreach (var r in activeRoutines)
        {
            if (r != null) StopCoroutine(r);
        }
        activeRoutines.Clear();
        isPlaying = false;
    }

    private IEnumerator ExecutePlay()
    {
        isPlaying = true;
        float playStartTime = Time.time;

        if (currentPlay.actions == null || currentPlay.actions.Length == 0)
        {
            Debug.LogWarning("[PlayReceiver] No actions in play data");
            yield break;
        }

        // Sort actions by startTime
        var sortedActions = new List<ActionInfo>(currentPlay.actions);
        sortedActions.Sort((a, b) => a.startTime.CompareTo(b.startTime));

        foreach (var action in sortedActions)
        {
            // Wait until this action's start time
            float waitUntil = playStartTime + action.startTime;
            while (Time.time < waitUntil)
            {
                yield return null;
            }

            // Dispatch based on action type
            Coroutine routine = null;
            switch (action.type)
            {
                case "playerRun":
                    routine = StartCoroutine(AnimatePlayerRun(action));
                    break;
                case "passBall":
                    routine = StartCoroutine(AnimatePassBall(action));
                    break;
                case "setPick":
                    routine = StartCoroutine(AnimateSetPick(action));
                    break;
                case "shoot":
                    routine = StartCoroutine(AnimateShoot(action));
                    break;
                default:
                    Debug.LogWarning("[PlayReceiver] Unknown action type: " + action.type);
                    break;
            }

            if (routine != null)
                activeRoutines.Add(routine);
        }

        // Wait for the play duration to finish
        yield return new WaitForSeconds(currentPlay.duration);
        isPlaying = false;
        Debug.Log("[PlayReceiver] Play complete: " + currentPlay.playName);
    }

    /// <summary>
    /// Finds the nearest player to a normalized position.
    /// Used when playerId is null to auto-assign actions.
    /// </summary>
    private Transform FindNearestPlayer(Vector3 worldPos)
    {
        Transform nearest = null;
        float minDist = float.MaxValue;

        foreach (var p in Players)
        {
            if (p == null) continue;
            float dist = Vector3.Distance(p.position, worldPos);
            if (dist < minDist)
            {
                minDist = dist;
                nearest = p;
            }
        }
        return nearest;
    }

    private Transform ResolvePlayer(ActionInfo action)
    {
        // If playerId is set, use that player
        if (action.playerId.HasValue && action.playerId.Value > 0)
        {
            int idx = action.playerId.Value - 1;
            if (idx >= 0 && idx < Players.Length && Players[idx] != null)
                return Players[idx];
        }

        // Otherwise find nearest player to the start position
        Vector3 startWorld = NormalizedToWorld(action.startPos[0], action.startPos[1]);
        return FindNearestPlayer(startWorld);
    }

    // ─── Animation Coroutines ───

    private IEnumerator AnimatePlayerRun(ActionInfo action)
    {
        Transform player = ResolvePlayer(action);
        if (player == null) yield break;

        Vector3 endWorld = NormalizedToWorld(action.endPos[0], action.endPos[1]);
        float duration = action.duration > 0 ? action.duration : 2f;
        float elapsed = 0f;
        Vector3 startPos = player.position;

        // Face movement direction
        Vector3 dir = (endWorld - startPos).normalized;
        if (dir != Vector3.zero)
            player.rotation = Quaternion.LookRotation(dir);

        while (elapsed < duration)
        {
            elapsed += Time.deltaTime;
            float t = Mathf.Clamp01(elapsed / duration);
            // Ease in-out for natural movement
            t = t * t * (3f - 2f * t);
            player.position = Vector3.Lerp(startPos, endWorld, t);
            yield return null;
        }

        player.position = endWorld;
    }

    private IEnumerator AnimatePassBall(ActionInfo action)
    {
        if (Ball == null)
        {
            Debug.LogWarning("[PlayReceiver] Ball not assigned — skipping pass animation");
            yield break;
        }

        Vector3 startWorld = NormalizedToWorld(action.startPos[0], action.startPos[1]);
        Vector3 endWorld = NormalizedToWorld(action.endPos[0], action.endPos[1]);
        float distance = Vector3.Distance(startWorld, endWorld);
        float duration = distance / BallPassSpeed;
        float elapsed = 0f;

        Ball.position = startWorld + Vector3.up * 1.2f; // chest height

        while (elapsed < duration)
        {
            elapsed += Time.deltaTime;
            float t = Mathf.Clamp01(elapsed / duration);
            Vector3 pos = Vector3.Lerp(startWorld, endWorld, t);
            // Add a slight arc
            pos.y = 1.2f + Mathf.Sin(t * Mathf.PI) * 0.5f;
            Ball.position = pos;
            yield return null;
        }

        Ball.position = endWorld + Vector3.up * 1.2f;
    }

    private IEnumerator AnimateSetPick(ActionInfo action)
    {
        Transform player = ResolvePlayer(action);
        if (player == null) yield break;

        Vector3 endWorld = NormalizedToWorld(action.endPos[0], action.endPos[1]);
        float duration = action.duration > 0 ? action.duration : 1.5f;
        float elapsed = 0f;
        Vector3 startPos = player.position;

        while (elapsed < duration * 0.6f)
        {
            elapsed += Time.deltaTime;
            float t = Mathf.Clamp01(elapsed / (duration * 0.6f));
            player.position = Vector3.Lerp(startPos, endWorld, t);
            yield return null;
        }

        player.position = endWorld;

        // Face perpendicular to the movement direction (screening stance)
        Vector3 moveDir = (endWorld - startPos).normalized;
        if (moveDir != Vector3.zero)
        {
            Vector3 screenDir = Vector3.Cross(moveDir, Vector3.up);
            player.rotation = Quaternion.LookRotation(screenDir);
        }

        // Hold the screen position for the remaining duration
        yield return new WaitForSeconds(duration * 0.4f);
    }

    private IEnumerator AnimateShoot(ActionInfo action)
    {
        Transform player = ResolvePlayer(action);
        if (player == null) yield break;

        // Move player to shooting position
        Vector3 shootPos = NormalizedToWorld(action.startPos[0], action.startPos[1]);
        Vector3 targetPos = NormalizedToWorld(action.endPos[0], action.endPos[1]);

        // Face the basket (end position)
        Vector3 dir = (targetPos - shootPos).normalized;
        if (dir != Vector3.zero)
            player.rotation = Quaternion.LookRotation(dir);

        // Animate ball if available
        if (Ball != null)
        {
            float duration = action.duration > 0 ? action.duration : 1.5f;
            float elapsed = 0f;
            Vector3 ballStart = shootPos + Vector3.up * 2f;
            Vector3 ballEnd = targetPos + Vector3.up * 3f; // rim height

            while (elapsed < duration)
            {
                elapsed += Time.deltaTime;
                float t = Mathf.Clamp01(elapsed / duration);
                Vector3 pos = Vector3.Lerp(ballStart, ballEnd, t);
                // Parabolic arc for the shot
                pos.y += Mathf.Sin(t * Mathf.PI) * 3f;
                Ball.position = pos;
                yield return null;
            }
        }
    }

    // ─── Public API for Unity UI buttons ───

    public void ReplayCurrentPlay()
    {
        if (currentPlay != null)
        {
            StopPlay();
            SetupPlayers();
            StartCoroutine(ExecutePlay());
        }
    }

    public void StopCurrentPlay()
    {
        StopPlay();
    }
}
