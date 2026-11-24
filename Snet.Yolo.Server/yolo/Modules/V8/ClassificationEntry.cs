// SPDX-License-Identifier: MIT
// SPDX-FileCopyrightText: 2023-2026 Niklas Swärd
// https://github.com/NickSwardh/YoloDotNet

namespace Snet.Yolo.Server.yolo.Modules.V8
{
    internal readonly struct ClassificationEntry(float confidence, int labelId)
    {
        public readonly float Confidence = confidence;  // confidence score
        public readonly int LabelId = labelId;          // index into labels array
    }
}
