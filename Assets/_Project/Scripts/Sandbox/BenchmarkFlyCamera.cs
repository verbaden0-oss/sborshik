using UnityEngine;
using UnityEngine.InputSystem;

namespace VoxelTear.Sandbox
{
    /// <summary>Свободная камера для стендов: WASD/QE — движение, ПКМ + мышь — обзор, Shift — быстрее.</summary>
    public class BenchmarkFlyCamera : MonoBehaviour
    {
        public float MoveSpeed = 6f;
        public float FastMultiplier = 4f;
        public float LookSensitivity = 0.12f;

        float m_Yaw, m_Pitch;

        void Start()
        {
            var e = transform.eulerAngles;
            m_Yaw = e.y;
            m_Pitch = e.x > 180f ? e.x - 360f : e.x;
        }

        void Update()
        {
            var keyboard = Keyboard.current;
            var mouse = Mouse.current;
            if (keyboard == null || mouse == null)
                return;

            if (mouse.rightButton.isPressed)
            {
                Vector2 delta = mouse.delta.ReadValue();
                m_Yaw += delta.x * LookSensitivity;
                m_Pitch = Mathf.Clamp(m_Pitch - delta.y * LookSensitivity, -89f, 89f);
                transform.rotation = Quaternion.Euler(m_Pitch, m_Yaw, 0f);
            }

            Vector3 move = Vector3.zero;
            if (keyboard.wKey.isPressed) move += Vector3.forward;
            if (keyboard.sKey.isPressed) move += Vector3.back;
            if (keyboard.dKey.isPressed) move += Vector3.right;
            if (keyboard.aKey.isPressed) move += Vector3.left;
            if (keyboard.eKey.isPressed) move += Vector3.up;
            if (keyboard.qKey.isPressed) move += Vector3.down;

            float speed = MoveSpeed * (keyboard.leftShiftKey.isPressed ? FastMultiplier : 1f);
            transform.Translate(move * (speed * Time.unscaledDeltaTime), Space.Self);
        }
    }
}
