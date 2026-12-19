using System.Numerics;

namespace GroundCon;

static class FlightAngles
{
    public static double? AngleOfAttack(float qw, float qx, float qy, float qz, float vx, float vy, float vz, float minSpeed)
    {
        var nedVelocity = new Vector3(vx, vy, vz);
        if (nedVelocity.Length() < minSpeed)
        {
            return null;
        }

        var bodyToNed = Quaternion.Normalize(new(qx, qy, qz, qw));
        var nedToBody = Quaternion.Conjugate(bodyToNed);
        var bodyVelocity = Vector3.Transform(nedVelocity, nedToBody);
        return Math.Atan2(bodyVelocity.Z, bodyVelocity.X) * 180 / Math.PI;
    }
}
