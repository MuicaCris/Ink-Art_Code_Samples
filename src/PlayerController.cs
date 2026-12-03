using UnityEngine;
using Unity.Netcode;
using System.Collections;
using System.Collections.Generic;
using InkAndArt.Combat;
using InkAndArt.Masks;

namespace InkAndArt.Player
{
    [RequireComponent(typeof(Rigidbody))]
    [RequireComponent(typeof(CapsuleCollider))]
    public class PlayerController : NetworkBehaviour
    {
        [Header("Settings")]
        public float moveSpeed = 8f;
        [Tooltip("Speed multiplier while holding Sprint.")]
        public float sprintMultiplier = 1.6f;
        public float jumpForce = 12f;
        [Tooltip("Extra gravity multiplier (1 = normal, higher = falls faster).")]
        public float gravityMultiplier = 7f;

        [Header("Crouch")]
        [Tooltip("Speed multiplier while crouched. Keep it under ~0.36: at 8 m/s, above ~2.9 m/s the animator switches to running.")]
        public float crouchSpeedMultiplier = 0.33f;
        [Tooltip("Capsule height when crouched (m). Standing height comes from the CapsuleCollider (2 m).")]
        public float crouchHeight = 1.2f;
        [Tooltip("Fraction of enemy detection range kept while crouched (0.5 = enemies must be twice as close to see you).")]
        [Range(0.1f, 1f)] public float crouchDetectionScale = 0.5f;

        [Header("Fall Damage")]
        [Tooltip("How far you can fall (m) without taking damage. A normal jump rises ~1.5 m, so it stays under the threshold.")]
        public float fallDamageSafeDistance = 4f;
        [Tooltip("Damage per metre fallen beyond the safe distance.")]
        public float fallDamagePerMeter = 8f;
        [Tooltip("Maximum damage from a single landing (0 = no cap).")]
        public float fallDamageMax = 80f;

        private float fallStartY;
        private bool wasGroundedLastFrame = true;

        private bool settling;

        private bool hasLandedOnce;

        [Header("Ground Check")]
        public LayerMask groundLayer;
        public float groundCheckDistance = 1.1f;
        [Tooltip("Radius of the ring of offset points around the centre used for the ground check.")]
        public float groundCheckOffsetRadius = 0.4f;

        private static readonly Vector3[] GroundCheckOffsets =
        {
            Vector3.zero,
            new Vector3(1f, 0f, 0f),
            new Vector3(-1f, 0f, 0f),
            new Vector3(0f, 0f, 1f),
            new Vector3(0f, 0f, -1f),
        };

        private const float WallNormalMaxY = 0.5f;
        private Vector3 wallNormal;
        private bool touchingWall;

        private void OnCollisionStay(Collision collision)
        {
            if (!IsOwner) return;
            for (int i = 0; i < collision.contactCount; i++)
            {
                Vector3 n = collision.GetContact(i).normal;
                if (Mathf.Abs(n.y) < WallNormalMaxY)
                {
                    wallNormal = n;
                    touchingWall = true;
                    return;
                }
            }
        }

        public static readonly List<PlayerController> ActivePlayers = new();

        public static PlayerController Local
        {
            get
            {
                for (int i = 0; i < ActivePlayers.Count; i++)
                {
                    var pc = ActivePlayers[i];
                    if (pc != null && pc.IsOwner && !BotSetup.IsBot(pc)) return pc;
                }
                return null;
            }
        }

        public static bool IsLocalPlayerOwned(NetworkBehaviour nb) =>
            nb != null && nb.IsOwner && !BotSetup.IsBot(nb);

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics() => ActivePlayers.Clear();

        private HealthComponent cachedHealth;
        public HealthComponent Health => cachedHealth ??= GetComponent<HealthComponent>();

        public NetworkVariable<bool> NetCrouching = new NetworkVariable<bool>(
            false, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Owner);

        public bool IsCrouching => NetCrouching.Value;

        public NetworkVariable<float> NetLookPitch = new NetworkVariable<float>(
            0f, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Owner);

        public static float DetectionScale(Transform target)
        {
            if (target == null) return 1f;
            for (int i = 0; i < ActivePlayers.Count; i++)
            {
                var pc = ActivePlayers[i];
                if (pc != null && pc.transform == target)
                    return pc.IsCrouching ? pc.crouchDetectionScale : 1f;
            }
            return 1f;
        }

        private Rigidbody rb;
        private bool isGrounded;
        public bool IsGrounded => isGrounded;

        public bool IsSettling => settling;

        private const float WashSlow = 0.45f;
        private float washUntil;

        public bool IsWashed => Time.time < washUntil;

        private void ApplyWaterWash(float seconds)
        {
            if (!IsServer || !IsSpawned) return;
            WaterWashClientRpc(seconds, new ClientRpcParams
            {
                Send = new ClientRpcSendParams { TargetClientIds = new[] { OwnerClientId } }
            });
        }

        [ClientRpc]
        private void WaterWashClientRpc(float seconds, ClientRpcParams p = default)
        {
            if (!IsOwner) return;
            bool fresh = !IsWashed;
            washUntil = Mathf.Max(washUntil, Time.time + seconds);
            if (fresh)
                InkAndArt.Core.ActionToast.Show("wash", "Washed out!", "no colors, slowed",
                                                InkAndArt.Core.ActionToast.State.Warn, "get out of the water");
        }

        private const float SpeedInkLinger = 0.5f;
        private float speedInkUntil, speedInkMult = 1f;

        public bool OnSpeedInk => Time.time < speedInkUntil;

        public void TouchSpeedInk(float multiplier)
        {
            if (!IsOwner) return;
            speedInkMult = Mathf.Max(1f, multiplier);
            speedInkUntil = Time.time + SpeedInkLinger;
        }

        public bool IsSprinting { get; private set; }
        public Rigidbody Rb => rb;

        public event System.Action OnJump;
        private Coroutine settleRoutine;
        private PlayerMaskInventory maskInventory;

        private bool isBot;
        private SmoothMapGenerator worldGenerator;

        public override void OnNetworkSpawn()
        {
            isBot = BotSetup.IsBot(this);

            rb = GetComponent<Rigidbody>();

            rb.constraints = RigidbodyConstraints.FreezeRotation;
            rb.interpolation = RigidbodyInterpolation.Interpolate;
            rb.collisionDetectionMode = CollisionDetectionMode.Continuous;

            if (rb.linearDamping < 5f) rb.linearDamping = 5f;

            groundLayer |= (1 << 7);

            if (!ActivePlayers.Contains(this))
                ActivePlayers.Add(this);

            maskInventory = GetComponent<PlayerMaskInventory>();

            if (GetComponent<PlayerCrouch>() == null)
                gameObject.AddComponent<PlayerCrouch>();

            if (IsOwner && !isBot)
            {
                settleRoutine = StartCoroutine(WaitForGroundThenSettle());
                if (!InkAndArt.Core.LoadingScreen.IsShowing)
                    InkAndArt.Core.LoadingScreen.Begin("Entering the page", "Drawing the world",
                        InkAndArt.Core.LoadingScreen.OverworldReady, 1.4f, 45f,
                        InkAndArt.Core.LoadingScreen.OverworldProgress, 20);
            }

            if (IsOwner && !isBot && GetComponent<PlayerFootsteps>() == null)
                gameObject.AddComponent<PlayerFootsteps>();
            if (IsOwner && !isBot)
                InkAndArt.Core.FirstRunHints.AttachIfNeeded(this);
        }

        public void ResettleOnGround()
        {
            if (!IsOwner || isBot) return;
            if (settleRoutine != null) StopCoroutine(settleRoutine);
            settleRoutine = StartCoroutine(WaitForGroundThenSettle());
        }

        private IEnumerator WaitForGroundThenSettle()
        {
            settling = true;
            rb.useGravity = false;
            rb.linearVelocity = Vector3.zero;
            Vector3 holdPosition = transform.position;

            if (worldGenerator == null) worldGenerator = FindFirstObjectByType<SmoothMapGenerator>();
            if (worldGenerator != null)
            {
                Vector3 dry = worldGenerator.NearestDryLand(holdPosition.x, holdPosition.z);
                float estimated = dry.y;
                holdPosition = new Vector3(dry.x, estimated + 2f, dry.z);
                transform.position = holdPosition;
                ResetFallTracking();
            }

            float timeout = 30f;
            while (timeout > 0f)
            {
                if (FindTerrainSurface(holdPosition, out Vector3 surface))
                {
                    transform.position = surface + Vector3.up * 2f;

                    wasGroundedLastFrame = true;
                    fallStartY = transform.position.y;
                    break;
                }

                transform.position = holdPosition;
                rb.linearVelocity = Vector3.zero;

                timeout -= Time.deltaTime;
                yield return null;
            }

            rb.linearVelocity = Vector3.zero;
            rb.angularVelocity = Vector3.zero;

            settling = false;
            rb.useGravity = true;
        }

        public void ResetFallTracking()
        {
            wasGroundedLastFrame = true;
            fallStartY = transform.position.y;

            hasLandedOnce = false;
        }

        private bool FindTerrainSurface(Vector3 around, out Vector3 surface)
        {
            surface = default;
            Vector3 origin = around + Vector3.up * 120f;
            RaycastHit[] hits = Physics.RaycastAll(origin, Vector3.down, 400f, groundLayer);

            float bestY = float.NegativeInfinity;
            foreach (var h in hits)
            {
                if (h.collider.GetComponentInParent<PlayerController>() != null) continue;
                if (h.point.y > bestY)
                {
                    bestY = h.point.y;
                    surface = h.point;
                }
            }
            if (bestY <= float.NegativeInfinity) return false;

            if (worldGenerator == null) worldGenerator = FindFirstObjectByType<SmoothMapGenerator>();
            if (worldGenerator != null)
            {
                float expected = worldGenerator.CalculateWorldHeight(around.x, around.z, out _);
                if (bestY < expected - 5f) return false;
            }

            return true;
        }

        public override void OnNetworkDespawn()
        {
            ActivePlayers.Remove(this);
        }

        void Update()
        {
            if (!IsOwner) return;
            if (isBot) return;

            isGrounded = false;
            for (int i = 0; i < GroundCheckOffsets.Length; i++)
            {
                Vector3 origin = transform.position + GroundCheckOffsets[i] * groundCheckOffsetRadius;
                if (Physics.Raycast(origin, Vector3.down, groundCheckDistance, groundLayer))
                {
                    isGrounded = true;
                    break;
                }
            }

            if (InkAndArt.Core.InputGate.Blocked) return;
            if (InkAndArt.Core.ChatSystem.IsTyping) return;

            if (Input.GetButtonDown("Jump") && isGrounded && !IsCrouching)
            {
                float jumpMult = maskInventory != null
                    ? maskInventory.GetMultiplier(MaskEffect.JumpBonus) : 1f;
                rb.AddForce(Vector3.up * (jumpForce * jumpMult), ForceMode.Impulse);
                OnJump?.Invoke();
            }

            if (!isGrounded)
            {
                if (wasGroundedLastFrame || transform.position.y > fallStartY)
                {
                    fallStartY = transform.position.y;
                }
            }
            else if (!wasGroundedLastFrame)
            {
                float fallDistance = fallStartY - transform.position.y;

                if (!hasLandedOnce)
                {
                    hasLandedOnce = true;
                }
                else if (fallDistance > fallDamageSafeDistance && Health != null)
                {
                    float dmg = (fallDistance - fallDamageSafeDistance) * fallDamagePerMeter;
                    if (fallDamageMax > 0f) dmg = Mathf.Min(dmg, fallDamageMax);
                    Health.TakeDamageServerRpc(dmg);
                }
            }
            wasGroundedLastFrame = isGrounded;
        }

        void FixedUpdate()
        {
            if (!IsOwner) return;

            if (!isGrounded && !settling)
                rb.AddForce(Vector3.down * Physics.gravity.magnitude * (gravityMultiplier - 1f), ForceMode.Acceleration);

            if (InkAndArt.Core.InputGate.Loading)
            {
                rb.linearVelocity = new Vector3(0f, Mathf.Min(rb.linearVelocity.y, 0f), 0f);
                IsSprinting = false;
                CameraFeel.SetSprint(0f);
                return;
            }

            bool typing = InkAndArt.Core.ChatSystem.IsTyping || InkAndArt.Core.InputGate.Blocked;
            float x = typing ? 0f : Input.GetAxisRaw("Horizontal");
            float z = typing ? 0f : Input.GetAxisRaw("Vertical");

            Vector3 move = transform.right * x + transform.forward * z;

            if (touchingWall)
            {
                float intoWall = Vector3.Dot(move, wallNormal);
                if (intoWall < 0f)
                    move -= wallNormal * intoWall;
            }
            touchingWall = false;

            bool sprinting = false;
            if (move.magnitude > 0.1f)
            {
                move.Normalize();
                float speedMult = maskInventory != null
                    ? maskInventory.GetMultiplier(MaskEffect.MoveSpeedBonus) : 1f;

                if (IsWashed) speedMult *= WashSlow;

                if (OnSpeedInk) speedMult *= speedInkMult;

                if (IsCrouching)
                    speedMult *= crouchSpeedMultiplier;
                else if (!typing && InkAndArt.Core.KeyBindings.Held(InkAndArt.Core.GameAction.Sprint))
                {
                    speedMult *= sprintMultiplier;
                    sprinting = true;
                }

                Vector3 targetVel = move * (moveSpeed * speedMult);
                rb.linearVelocity = new Vector3(targetVel.x, rb.linearVelocity.y, targetVel.z);
            }

            IsSprinting = sprinting;
            CameraFeel.SetSprint(sprinting || (OnSpeedInk && move.magnitude > 0.1f) ? 1f : 0f);
        }

        private void OnDrawGizmos()
        {
            Gizmos.color = isGrounded ? Color.green : Color.red;
            Gizmos.DrawLine(transform.position, transform.position + Vector3.down * groundCheckDistance);
        }
    }
}
