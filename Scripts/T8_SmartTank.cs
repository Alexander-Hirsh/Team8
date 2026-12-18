using System.Collections.Generic;
using UnityEngine;
using static AStar;

public class T8_SmartTank : AITank
{
    public enum CombatStrategy
    {
        Balanced,
        Aggressive,
        Defensive
    }

    private enum AIState
    {
        Patrol,
        RecoverResources,
        DodgeToSide,
        WaitForEnemyShot,
        CounterFire,
        RetreatAfterPickup,
        AttackBase
    }

    public CombatStrategy strategy;
    public HeuristicMode pathHeuristic;
    public bool logStateChanges = true; 
    public float estimatedProjectileSpeed = 60f;
    public float minimumCombatRange = 25f;
    public float projectileDetectionRadius = 60f;
    public float projectileThreatRadius = 5f;
    public float projectilePredictionHorizon = 3f;
    public float combatDisengageDistance = 45f;
    public float combatReengageDistance = 32f;
    public float fleeingSpeedThreshold = 1.5f;
    public float fleeingDisengageDelay = 1f;
    public float evasionDistance = 25f;
    [Range(0f, 1f)]
    public float evasionSpeed = 0.4f;
    public float evasionTimeout = 1.25f;
    public float counterfireDelayAfterShot = 0.85f;
    public float enemyMemoryDuration = 10f;
    public float retreatDistanceAfterPickup = 14f;
    public float retreatDuration = 3f;

    private readonly Collider[] projectileColliders = new Collider[64];
    private readonly Dictionary<int, float> handledEnemyProjectiles = new Dictionary<int, float>();
    private AIState currentState;
    private bool stateInitialized;
    private GameObject enemyTarget;
    private GameObject disengagedEnemy;
    private GameObject consumableTarget;
    private GameObject enemyBaseTarget;
    private GameObject combatPosition;
    private GameObject retreatPosition;
    private GameObject predictedAimPoint;
    private GameObject sampledEnemy;
    private float lastEnemySeenAt;
    private float enemyFleeingSince = -1f;
    private Vector3 previousEnemyPosition;
    private float previousEnemySampleTime;
    private Vector3 enemyVelocity;
    private Vector3 evasionDirection;
    private float dodgeEndsAt;
    private bool enemyShotPending;
    private float counterfireAt;
    private bool dodgeStartedForShot;
    private bool retreatingAfterPickup;
    private float retreatEndsAt;
    private Vector3 retreatDirection;

    public override void AITankStart()
    {
        combatPosition = new GameObject("T8_CombatPosition");
        combatPosition.hideFlags = HideFlags.HideAndDontSave;
        retreatPosition = new GameObject("T8_RetreatPosition");
        retreatPosition.hideFlags = HideFlags.HideAndDontSave;
        predictedAimPoint = new GameObject("T8_PredictedAimPoint");
        predictedAimPoint.hideFlags = HideFlags.HideAndDontSave;
    }

    public override void AITankUpdate()
    {
        RefreshTargets();
        UpdateEnemyVelocity();
        UpdateCombatDisengagement();
        if (enemyTarget != null)
        {
            UpdatePredictedAimPoint(enemyTarget);
            if (TryDetectEnemyShot() && !enemyShotPending)
            {
                enemyShotPending = true;
                counterfireAt = Time.time + counterfireDelayAfterShot;
            }
        }
        else
        {
            enemyShotPending = false;
        }

        AIState nextState = ChooseState();
        if (nextState == AIState.DodgeToSide && currentState != AIState.DodgeToSide)
        {
            BeginCombatDodge();
        }

        if (nextState == AIState.CounterFire && currentState != AIState.CounterFire)
        {
            enemyShotPending = false;
            dodgeStartedForShot = false;
        }

        SetState(nextState);

        switch (currentState)
        {
            case AIState.RecoverResources:
                a_FollowPathToPoint(consumableTarget, 0.9f, pathHeuristic);
                break;
            case AIState.DodgeToSide:
                a_FaceTurretToPoint(predictedAimPoint);
                a_FollowPathToPoint(combatPosition, Mathf.Clamp01(evasionSpeed), pathHeuristic);
                break;
            case AIState.WaitForEnemyShot:
                WaitForEnemyShot();
                break;
            case AIState.CounterFire:
                CounterFire();
                break;
            case AIState.RetreatAfterPickup:
                RetreatAfterPickup();
                break;
            case AIState.AttackBase:
                AttackBase();
                break;
            default:
                a_FollowPathToRandomPoint(0.75f, pathHeuristic);
                break;
        }
    }

    public override void AIOnCollisionEnter(Collision collision)
    {
        if (enemyTarget != null && IsPickup(collision.gameObject))
        {
            retreatDirection = transform.position - enemyTarget.transform.position;
            retreatDirection.y = 0f;
            if (retreatDirection.sqrMagnitude < 0.01f)
            {
                retreatDirection = -transform.forward;
            }

            retreatDirection.Normalize();
            retreatPosition.transform.position = transform.position + retreatDirection * retreatDistanceAfterPickup;
            retreatPosition.transform.position = new Vector3(
                retreatPosition.transform.position.x,
                transform.position.y,
                retreatPosition.transform.position.z);
            retreatingAfterPickup = true;
            retreatEndsAt = Time.time + retreatDuration;
        }
    }

    private void RefreshTargets()
    {
        GameObject visibleEnemy = FindHighestThreat(a_TanksFound);
        if (disengagedEnemy != null)
        {
            float distanceToDisengagedEnemy = Vector3.Distance(transform.position, disengagedEnemy.transform.position);
            if (distanceToDisengagedEnemy <= combatReengageDistance)
            {
                disengagedEnemy = null;
            }
            else if (visibleEnemy == disengagedEnemy)
            {
                visibleEnemy = null;
            }
        }

        if (visibleEnemy != null)
        {
            enemyTarget = visibleEnemy;
            lastEnemySeenAt = Time.time;
        }
        else if (enemyTarget == null || Time.time - lastEnemySeenAt > enemyMemoryDuration)
        {
            enemyTarget = null;
        }

        consumableTarget = FindBestPickup(a_ConsumablesFound, enemyTarget != null);
        enemyBaseTarget = FindClosestTarget(a_BasesFound);
    }

    private GameObject FindHighestThreat(Dictionary<GameObject, float> visibleTargets)
    {
        GameObject bestTarget = null;
        float highestThreat = float.MinValue;

        foreach (KeyValuePair<GameObject, float> entry in visibleTargets)
        {
            GameObject target = entry.Key;
            if (target == null)
            {
                continue;
            }

            Vector3 directionToTank = (transform.position - target.transform.position).normalized;
            float facingThreat = Mathf.Max(0f, Vector3.Dot(target.transform.forward, directionToTank));
            float threat = 100f / (entry.Value + 1f) + facingThreat * 0.25f;

            if (threat > highestThreat)
            {
                highestThreat = threat;
                bestTarget = target;
            }
        }

        return bestTarget;
    }

    private GameObject FindBestPickup(Dictionary<GameObject, float> visiblePickups, bool inCombat)
    {
        if (!inCombat)
        {
            return FindClosestTarget(visiblePickups);
        }

        GameObject bestPickup = null;
        int bestPriority = int.MaxValue;
        float closestDistance = float.MaxValue;

        foreach (KeyValuePair<GameObject, float> entry in visiblePickups)
        {
            if (entry.Key == null)
            {
                continue;
            }

            int priority = GetCombatPickupPriority(entry.Key);
            if (priority >= 0 && (priority < bestPriority || (priority == bestPriority && entry.Value < closestDistance)))
            {
                bestPickup = entry.Key;
                bestPriority = priority;
                closestDistance = entry.Value;
            }
        }

        return bestPickup;
    }

    private int GetCombatPickupPriority(GameObject pickup)
    {
        if (pickup.CompareTag("Fuel") && a_GetFuelLevel < 40f)
        {
            return 0;
        }

        if (pickup.CompareTag("Health") && a_GetHealthLevel < 65f)
        {
            return 1;
        }

        if (pickup.CompareTag("Ammo") && a_GetAmmoLevel < 8f)
        {
            return 2;
        }

        return -1;
    }

    private bool IsPickup(GameObject target)
    {
        return target.CompareTag("Fuel") || target.CompareTag("Health") || target.CompareTag("Ammo");
    }

    private GameObject FindClosestTarget(Dictionary<GameObject, float> visibleTargets)
    {
        GameObject closestTarget = null;
        float closestDistance = float.MaxValue;

        foreach (KeyValuePair<GameObject, float> entry in visibleTargets)
        {
            if (entry.Key != null && entry.Value < closestDistance)
            {
                closestTarget = entry.Key;
                closestDistance = entry.Value;
            }
        }

        return closestTarget;
    }

    private AIState ChooseState()
    {
        if (currentState == AIState.CounterFire && a_IsFiring)
        {
            return AIState.CounterFire;
        }

        if (retreatingAfterPickup)
        {
            bool reachedRetreatPoint = retreatPosition != null
                && Vector3.Distance(transform.position, retreatPosition.transform.position) <= 3f;
            if (enemyTarget == null || Time.time >= retreatEndsAt || reachedRetreatPoint)
            {
                retreatingAfterPickup = false;
            }
            else
            {
                return AIState.RetreatAfterPickup;
            }
        }

        if (consumableTarget != null)
        {
            return AIState.RecoverResources;
        }

        if (enemyTarget != null && a_GetAmmoLevel > 0f)
        {
            if (currentState == AIState.DodgeToSide || currentState == AIState.WaitForEnemyShot)
            {
                if (currentState == AIState.WaitForEnemyShot)
                {
                    if (enemyShotPending && !dodgeStartedForShot)
                    {
                        return AIState.DodgeToSide;
                    }

                    return enemyShotPending && Time.time >= counterfireAt
                        ? AIState.CounterFire
                        : AIState.WaitForEnemyShot;
                }

                bool reachedDodgePoint = combatPosition != null
                    && Vector3.Distance(transform.position, combatPosition.transform.position) <= Mathf.Min(2f, evasionDistance * 0.25f);
                return !reachedDodgePoint && Time.time < dodgeEndsAt
                    ? AIState.DodgeToSide
                    : Time.time >= counterfireAt ? AIState.CounterFire : AIState.WaitForEnemyShot;
            }

            if (currentState == AIState.CounterFire && a_IsFiring)
            {
                return AIState.CounterFire;
            }

            if (currentState == AIState.CounterFire)
            {
                return AIState.WaitForEnemyShot;
            }

            return AIState.WaitForEnemyShot;
        }

        if (enemyBaseTarget != null && a_GetAmmoLevel > 0f)
        {
            return AIState.AttackBase;
        }

        return AIState.Patrol;
    }

    private void SetState(AIState nextState)
    {
        if (stateInitialized && currentState == nextState)
        {
            return;
        }

        currentState = nextState;
        stateInitialized = true;

        if (logStateChanges)
        {
            Debug.Log($"{name} AI state: {currentState}", this);
        }
    }

    private void BeginCombatDodge()
    {
        dodgeStartedForShot = enemyShotPending;
        Vector3 awayFromEnemy = transform.position - enemyTarget.transform.position;
        awayFromEnemy.y = 0f;
        if (awayFromEnemy.sqrMagnitude < 0.01f)
        {
            awayFromEnemy = -transform.forward;
        }

        awayFromEnemy.Normalize();
        Vector3 sideA = Vector3.Cross(Vector3.up, awayFromEnemy).normalized;
        Vector3 sideB = -sideA;
        Vector3 hullFacing = transform.forward;
        hullFacing.y = 0f;
        hullFacing.Normalize();
        float sideAFacing = Vector3.Dot(sideA, hullFacing);
        float sideBFacing = Vector3.Dot(sideB, hullFacing);
        if (Mathf.Abs(sideAFacing - sideBFacing) < 0.05f)
        {
            Vector3 hullRight = transform.right;
            hullRight.y = 0f;
            hullRight.Normalize();
            evasionDirection = Vector3.Dot(sideA, hullRight) >= Vector3.Dot(sideB, hullRight)
                ? sideA
                : sideB;
        }
        else
        {
            evasionDirection = sideAFacing > sideBFacing ? sideA : sideB;
        }

        combatPosition.transform.position = transform.position + evasionDirection * evasionDistance;
        combatPosition.transform.position = new Vector3(
            combatPosition.transform.position.x,
            transform.position.y,
            combatPosition.transform.position.z);
        dodgeEndsAt = Time.time + evasionTimeout;
    }

    private void CounterFire()
    {
        if (enemyTarget == null || a_IsFiring)
        {
            return;
        }

        a_StopTank();
        a_FaceTurretToPoint(predictedAimPoint);
        a_FireAtPoint(predictedAimPoint);
    }

    private void WaitForEnemyShot()
    {
        if (enemyTarget == null || a_IsFiring)
        {
            return;
        }

        a_FaceTurretToPoint(predictedAimPoint);
        a_StopTank();
    }

    private void RetreatAfterPickup()
    {
        if (retreatPosition == null)
        {
            retreatingAfterPickup = false;
            return;
        }

        a_FollowPathToPoint(retreatPosition, 0.9f, pathHeuristic);
    }

    private bool TryDetectEnemyShot()
    {
        int colliderCount = Physics.OverlapSphereNonAlloc(
            transform.position,
            projectileDetectionRadius,
            projectileColliders,
            ~0,
            QueryTriggerInteraction.Collide);

        for (int i = 0; i < colliderCount; i++)
        {
            Collider candidate = projectileColliders[i];
            if (candidate == null || !candidate.CompareTag("Projectile"))
            {
                continue;
            }

            int projectileId = candidate.GetInstanceID();
            if (handledEnemyProjectiles.TryGetValue(projectileId, out float handledUntil))
            {
                if (handledUntil > Time.time)
                {
                    continue;
                }

                handledEnemyProjectiles.Remove(projectileId);
            }

            Rigidbody projectileBody = candidate.attachedRigidbody;
            if (projectileBody == null || projectileBody.isKinematic || projectileBody.linearVelocity.sqrMagnitude < 1f)
            {
                continue;
            }

            AITank enemyTank = enemyTarget.GetComponentInParent<AITank>();
            Vector3 enemyPosition = enemyTank != null ? enemyTank.transform.position : enemyTarget.transform.position;
            Vector3 fromEnemy = projectileBody.position - enemyPosition;
            Vector3 shotVelocity = projectileBody.linearVelocity;
            Vector3 relativePosition = transform.position - projectileBody.position;
            fromEnemy.y = 0f;
            shotVelocity.y = 0f;
            relativePosition.y = 0f;

            if (fromEnemy.sqrMagnitude < 1f || shotVelocity.sqrMagnitude < 1f)
            {
                continue;
            }

            bool movingAwayFromEnemy = Vector3.Dot(fromEnemy.normalized, shotVelocity.normalized) > 0.3f;
            float timeToClosestApproach = Vector3.Dot(relativePosition, shotVelocity) / shotVelocity.sqrMagnitude;
            if (!movingAwayFromEnemy || timeToClosestApproach <= 0f || timeToClosestApproach > projectilePredictionHorizon)
            {
                continue;
            }

            Vector3 closestApproach = relativePosition - shotVelocity * timeToClosestApproach;
            if (closestApproach.sqrMagnitude <= projectileThreatRadius * projectileThreatRadius)
            {
                handledEnemyProjectiles[projectileId] = Time.time + 10f;
                return true;
            }
        }

        return false;
    }

    private void UpdateCombatDisengagement()
    {
        if (enemyTarget == null)
        {
            enemyFleeingSince = -1f;
            return;
        }

        Vector3 toEnemy = enemyTarget.transform.position - transform.position;
        toEnemy.y = 0f;
        float distance = toEnemy.magnitude;
        float movingAwaySpeed = toEnemy.sqrMagnitude > 0.01f
            ? Vector3.Dot(enemyVelocity, toEnemy.normalized)
            : 0f;

        if (distance >= combatDisengageDistance && movingAwaySpeed >= fleeingSpeedThreshold)
        {
            if (enemyFleeingSince < 0f)
            {
                enemyFleeingSince = Time.time;
            }

            if (Time.time - enemyFleeingSince >= fleeingDisengageDelay)
            {
                disengagedEnemy = enemyTarget;
                enemyTarget = null;
                sampledEnemy = null;
                enemyShotPending = false;
                enemyFleeingSince = -1f;
            }
        }
        else
        {
            enemyFleeingSince = -1f;
        }
    }

    private void AttackBase()
    {
        if (Vector3.Distance(transform.position, enemyBaseTarget.transform.position) > 25f)
        {
            a_FollowPathToPoint(enemyBaseTarget, 0.85f, pathHeuristic);
            return;
        }

        a_FaceTurretToPoint(enemyBaseTarget);
        a_FireAtPoint(enemyBaseTarget);
    }

    private void UpdateEnemyVelocity()
    {
        if (enemyTarget == null)
        {
            sampledEnemy = null;
            enemyVelocity = Vector3.zero;
            return;
        }

        float now = Time.time;
        if (sampledEnemy != enemyTarget)
        {
            sampledEnemy = enemyTarget;
            previousEnemyPosition = enemyTarget.transform.position;
            previousEnemySampleTime = now;
            enemyVelocity = Vector3.zero;
            return;
        }

        Rigidbody targetBody = enemyTarget.GetComponentInParent<Rigidbody>();
        if (targetBody != null)
        {
            enemyVelocity = targetBody.linearVelocity;
        }
        else
        {
            float elapsed = now - previousEnemySampleTime;
            if (elapsed > 0f)
            {
                enemyVelocity = (enemyTarget.transform.position - previousEnemyPosition) / elapsed;
            }
        }

        previousEnemyPosition = enemyTarget.transform.position;
        previousEnemySampleTime = now;
    }

    private void UpdatePredictedAimPoint(GameObject target)
    {
        float speed = Mathf.Max(1f, estimatedProjectileSpeed);
        float distance = Vector3.Distance(transform.position, target.transform.position);
        float leadTime = Mathf.Clamp(distance / speed, 0f, 1.5f);
        Vector3 predictedPosition = target.transform.position + enemyVelocity * leadTime;
        predictedPosition.y = target.transform.position.y;
        predictedAimPoint.transform.position = predictedPosition;
    }

    private void OnDestroy()
    {
        if (combatPosition != null)
        {
            Destroy(combatPosition);
        }

        if (retreatPosition != null)
        {
            Destroy(retreatPosition);
        }

        if (predictedAimPoint != null)
        {
            Destroy(predictedAimPoint);
        }
    }
}
