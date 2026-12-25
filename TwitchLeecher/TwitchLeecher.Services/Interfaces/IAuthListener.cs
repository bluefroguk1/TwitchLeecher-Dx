namespace TwitchLeecher.Services.Interfaces
{
    public interface IAuthListener
    {
        /// <summary>
        /// Listens on localhost for the token that the user's own browser hands over.
        /// Returns a one-time code; a token is only accepted together with this code
        /// (as OAuth "state" or as "code" next to "sub_token").
        /// </summary>
        string StartListenForToken();
    }
}
