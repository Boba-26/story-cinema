using System;

namespace AlternativeHistory
{
    [Serializable]
    public sealed class MoviePlan
    {
        public MovieShot[] shots;
        public bool adapted;
    }

    [Serializable]
    public sealed class MovieShot
    {
        public int number;
        public string spoken;
        public string image;
    }
}
