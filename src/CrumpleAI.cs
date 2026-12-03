using UnityEngine;
using Unity.Netcode;
using InkAndArt.Core;
using InkAndArt.Player;

namespace InkAndArt.Combat
{
    public class CrumpleAI : NetworkBehaviour
    {
        [Header("Ambush")]
        [Tooltip("Distance at which it springs when a player steps too close.")]
        [SerializeField] private float triggerRange = 4f;
        [Tooltip("Distance at which it gives up the chase and crumples back up.")]
        [SerializeField] private float loseRange = 12f;
        [Tooltip("Unfold duration (s) before it can strike.")]
        [SerializeField] private float unfoldDuration = 0.45f;
        [Tooltip("Refold duration (s) before it turns back into scenery.")]
        [SerializeField] private float refoldDuration = 1.2f;

        [Header("Attack (jerky strikes)")]
        [Tooltip("Strike range.")]
        [SerializeField] private float strikeRange = 1.8f;
        [Tooltip("Damage per strike.")]
        [SerializeField] private float strikeDamage = 8f;
        [Tooltip("Time (s) between strikes.")]
        [SerializeField] private float strikeInterval = 0.9f;

        [Header("Movement (broken limbs: jerky, stuttering lunges)")]
        [SerializeField] private float lungeDistance = 1.6f;
        [SerializeField] private float lungeDuration = 0.22f;
        [SerializeField] private float lungePause = 0.35f;

        [Header("Stalking (balled up, only while unwatched)")]
        [Tooltip("Distance at which it starts rolling towards players.")]
        [SerializeField] private float stalkRange = 22f;
        [Tooltip("Rolling speed while balled up (m/s).")]
        [SerializeField] private float stalkSpeed = 1.4f;
        [Tooltip("How wide a player's gaze freezes it (cosine of the angle from the look direction).")]
        [SerializeField] private float watchedDot = 0.55f;
        [Tooltip("Range at which a LiDAR alarm wakes it.")]
        [SerializeField] private float alarmWakeRange = 60f;

        public float UnfoldDuration => unfoldDuration;
        public float RefoldDuration => refoldDuration;

        public NetworkVariable<byte> VisualState = new NetworkVariable<byte>(
            0, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);

        private enum State : byte { Dormant = 0, Unfolding = 1, Attacking = 2, Refolding = 3 }

        private State state = State.Dormant;
        private PlayerController target;
        private float stateTimer;
        private float strikeTimer;
        private Vector3 lungeFrom, lungeTo;
        private bool lunging;
        private float lungeT;
        private SmoothMapGenerator mapGen;

        public override void OnNetworkSpawn()
        {
            if (GetComponent<CrumpleVisual>() == null)
                gameObject.AddComponent<CrumpleVisual>();

            if (!IsServer) { enabled = false; return; }
            mapGen = FindAnyObjectByType<SmoothMapGenerator>();
            SetState(State.Dormant);
        }

        private void Update()
        {
            if (!IsServer || !IsSpawned) return;

            switch (state)
            {
                case State.Dormant:   TickDormant();   break;
                case State.Unfolding: TickUnfolding(); break;
                case State.Attacking: TickAttacking(); break;
                case State.Refolding: TickRefolding(); break;
            }
        }

        private void SetState(State s)
        {
            state = s;
            VisualState.Value = (byte)s;
            stateTimer = 0f;
        }

        private void TickDormant()
        {
            if (AlarmTarget(out var marked) && Vector3.Distance(marked.transform.position, transform.position) <= alarmWakeRange)
            {
                target = marked;
                SetState(State.Unfolding);
                return;
            }

            var p = NearestPlayer(out float dist);
            if (p == null) return;
            if (dist <= triggerRange)
            {
                target = p;
                SetState(State.Unfolding);
                return;
            }
            if (dist <= stalkRange && !IsWatched()) Creep(p);
        }

        private bool IsWatched()
        {
            var players = PlayerController.ActivePlayers;
            if (players == null) return false;
            for (int i = 0; i < players.Count; i++)
            {
                var p = players[i];
                if (p == null) continue;
                Vector3 toMe = transform.position - p.transform.position; toMe.y = 0f;
                Vector3 look = p.transform.forward; look.y = 0f;
                if (toMe.sqrMagnitude < 0.01f || look.sqrMagnitude < 0.01f) continue;
                if (Vector3.Dot(look.normalized, toMe.normalized) >= watchedDot) return true;
            }
            return false;
        }

        private void Creep(PlayerController p)
        {
            Vector3 to = p.transform.position - transform.position; to.y = 0f;
            if (to.magnitude <= triggerRange * 0.8f) return;
            Vector3 next = transform.position + to.normalized * stalkSpeed * Time.deltaTime;
            next.y = GroundY(next.x, next.z);
            transform.position = next;
        }

        private bool AlarmTarget(out PlayerController p)
        {
            p = null;
            return LidarRaycastAI.TryGetAlertTarget(transform.position, out Transform t) && t.TryGetComponent(out p);
        }

        public void ForceWake()
        {
            if (!IsServer || state != State.Dormant) return;
            target = NearestPlayer(out _);
            SetState(State.Unfolding);
        }

        private void TickUnfolding()
        {
            stateTimer += Time.deltaTime;
            if (stateTimer < unfoldDuration) return;
            strikeTimer = 0f;
            lunging = false;
            SetState(State.Attacking);
        }

        private void TickAttacking()
        {
            if (target == null) { SetState(State.Refolding); return; }

            Vector3 toTarget = target.transform.position - transform.position;
            toTarget.y = 0f;
            float dist = toTarget.magnitude;

            bool chasingMarked = AlarmTarget(out var marked) && marked == target;
            if (dist > loseRange && !chasingMarked) { target = null; SetState(State.Refolding); return; }

            if (toTarget.sqrMagnitude > 0.01f)
                transform.rotation = Quaternion.Slerp(transform.rotation,
                    Quaternion.LookRotation(toTarget.normalized, Vector3.up), 10f * Time.deltaTime);

            strikeTimer -= Time.deltaTime;
            if (dist <= strikeRange)
            {
                if (strikeTimer <= 0f)
                {
                    strikeTimer = strikeInterval;
                    var hp = target.Health;
                    if (hp != null) hp.ApplyDamage(strikeDamage, ulong.MaxValue);
                }
                lunging = false;
                return;
            }

            if (!lunging)
            {
                stateTimer += Time.deltaTime;
                if (stateTimer < lungePause) return;
                stateTimer = 0f;

                Vector3 dir = toTarget.normalized;
                lungeFrom = transform.position;
                Vector3 to = lungeFrom + dir * Mathf.Min(lungeDistance, dist);
                to.y = GroundY(to.x, to.z);
                lungeTo = to;
                lungeT = 0f;
                lunging = true;
            }
            else
            {
                lungeT += Time.deltaTime / Mathf.Max(0.05f, lungeDuration);
                float eased = 1f - (1f - Mathf.Clamp01(lungeT)) * (1f - Mathf.Clamp01(lungeT));
                transform.position = Vector3.Lerp(lungeFrom, lungeTo, eased);
                if (lungeT >= 1f) lunging = false;
            }
        }

        private void TickRefolding()
        {
            stateTimer += Time.deltaTime;
            if (stateTimer < refoldDuration) return;
            SetState(State.Dormant);
        }

        private PlayerController NearestPlayer(out float distance)
        {
            distance = float.MaxValue;
            PlayerController best = null;
            var players = PlayerController.ActivePlayers;
            if (players == null) return null;

            Vector3 pos = transform.position;
            for (int i = 0; i < players.Count; i++)
            {
                var p = players[i];
                if (p == null) continue;
                float d = Vector3.Distance(p.transform.position, pos);
                if (d < distance) { distance = d; best = p; }
            }
            return best;
        }

        private float GroundY(float x, float z)
        {
            if (mapGen == null) mapGen = FindAnyObjectByType<SmoothMapGenerator>();
            return GroundProbe.Height(x, z, transform.position.y, mapGen) + 0.5f;
        }
    }
}
