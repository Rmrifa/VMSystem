using NLog.Targets;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace VMSystem.AGV
{
    public class clsAGVSimulationV2 : clsAGVSimulation
    {
        public clsAGVSimulationV2(clsAGVTaskDisaptchModule dispatcherModule) : base(dispatcherModule)
        {
        }
        protected override async Task MoveChangeSimulation(double CurrentX, double CurrentY, double theta, double TargetX, double TargetY, double speed = 2, CancellationToken token = default)
        {
            const double positionEpsilon = 0.01; // 1 cm
            const int loopDelayMs = 20;          // 更新頻率（50Hz）

            runningSTatus.Coordination.X = CurrentX;
            runningSTatus.Coordination.Y = CurrentY;

            Stopwatch sw = Stopwatch.StartNew();
            double lastTime = sw.Elapsed.TotalSeconds;

            while (true)
            {
                token.ThrowIfCancellationRequested();

                if (moveCancelTokenSource?.IsCancellationRequested == true)
                    return;

                // ===== 障礙暫停 =====
                if (ObstacleSimulation)
                {
                    await Task.Delay(loopDelayMs, token);
                    lastTime = sw.Elapsed.TotalSeconds; // 重置時間差，避免跳躍
                    continue;
                }

                // ===== 計算 deltaTime（秒）=====
                double now = sw.Elapsed.TotalSeconds;
                double deltaTime = now - lastTime;
                lastTime = now;

                // 防止第一次或系統卡頓造成 deltaTime 爆大
                if (deltaTime <= 0 || deltaTime > 0.2)
                    deltaTime = 0.02;

                // ===== 計算距離 =====
                double dx = TargetX - runningSTatus.Coordination.X;
                double dy = TargetY - runningSTatus.Coordination.Y;
                double distance = Math.Sqrt(dx * dx + dy * dy);

                // ===== 到達目標 =====
                if (distance <= positionEpsilon)
                    break;

                // ===== 單步移動距離 =====
                double step = speed * deltaTime;

                if (distance <= step)
                {
                    runningSTatus.Coordination.X = TargetX;
                    runningSTatus.Coordination.Y = TargetY;
                    break;
                }

                // ===== 正規化方向 =====
                double dirX = dx / distance;
                double dirY = dy / distance;

                // ===== 更新座標 =====
                runningSTatus.Coordination.X += dirX * step;
                runningSTatus.Coordination.Y += dirY * step;

                await Task.Delay(loopDelayMs, token);
            }

            // ===== 最終對齊 =====
            runningSTatus.Coordination.X = TargetX;
            runningSTatus.Coordination.Y = TargetY;

            // ===== 累積里程 =====
            double totalDx = TargetX - CurrentX;
            double totalDy = TargetY - CurrentY;
            Mileage += Math.Sqrt(totalDx * totalDx + totalDy * totalDy);
        }
        protected override async Task SimulationThetaChange(double currentAngle, double targetAngle, CancellationToken token = default)
        {
            const double angleEpsilon = 0.5; // 度
            const int loopDelayMs = 10;

            currentAngle = NormalizeAngle(currentAngle);
            targetAngle = NormalizeAngle(targetAngle);

            // ✅ 角度已很接近 → 直接完成
            double initialDiff = NormalizeAngle(targetAngle - currentAngle);
            if (Math.Abs(initialDiff) <= 3)
            {
                runningSTatus.Coordination.Theta = targetAngle;
                return;
            }

            // ↓↓↓ 以下才進入旋轉模擬 ↓↓↓
            //runningSTatus.Coordination.Theta = currentAngle;

            targetAngle = NormalizeAngle(targetAngle);

            double angularSpeed = parameters.RotationSpeed * parameters.SpeedUpRate; // deg/s

            Stopwatch sw = Stopwatch.StartNew();
            double lastTime = sw.Elapsed.TotalSeconds;

            while (true)
            {
                token.ThrowIfCancellationRequested();

                if (moveCancelTokenSource?.IsCancellationRequested == true)
                    return;

                if (ObstacleSimulation)
                {
                    await Task.Delay(loopDelayMs, token);
                    lastTime = sw.Elapsed.TotalSeconds;
                    continue;
                }

                double now = sw.Elapsed.TotalSeconds;
                double deltaTime = now - lastTime;
                lastTime = now;

                if (deltaTime <= 0 || deltaTime > 0.2)
                    deltaTime = 0.01;

                // ✅ 最短剩餘角度（-180 ~ +180）
                double remaining = NormalizeAngle( targetAngle - runningSTatus.Coordination.Theta);

                if (Math.Abs(remaining) <= angleEpsilon)
                    break;

                double step = angularSpeed * deltaTime;

                // ✅ 不可能 overshoot
                if (Math.Abs(remaining) <= step)
                {
                    runningSTatus.Coordination.Theta = targetAngle;
                    break;
                }

                // ✅ 每圈根據 remaining 正負決定方向
                runningSTatus.Coordination.Theta = NormalizeAngle(
                    runningSTatus.Coordination.Theta + Math.Sign(remaining) * step);

                await Task.Delay(loopDelayMs, token);
            }

            runningSTatus.Coordination.Theta = targetAngle;
        }


        private double NormalizeAngle(double angle)
        {
            while (angle > 180) angle -= 360;
            while (angle < -180) angle += 360;
            return angle;
        }
    }
}
