## Contributing

I don't care if AI is used as long as the code is sane and follows the project structure.   
  
### Git strategy

I'm loosely following the git flow strategy.   
  
`develop` is the default branch, so any features or bug fixes should branch off of that and PR's should point to there.

When `develop` reaches a point where I think it should be a new version, it gets released:

1. Set the new version in `VERSION` (`MAJOR.MINOR.PATCH`) through a PR into `develop`.
2. Fast-forward `main` to that commit and push it (`git push origin develop:main`).

The **Release** workflow then tags the commit `v<VERSION>`, creates the GitHub release with generated notes, and runs **Publish Docker image** on the tag for the versioned images (`1.2.3`, `1.2`, `1`). Pushing `main` without changing `VERSION` doesn't release anything.
  
### Pull Requests

I don't care if you use AI as long as these general guidelines are followed:  
   
- The code needs to be scoped to a single feature or bug fix  
- All code additions need to be unit tested
- The `README` should be updated for any new features